using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Pen.Platform;

namespace Pen.Sessions;

/// <summary>Runs a session's agent: the docker compose run of its command, with the secrets in its env.</summary>
/// <param name="session">The session.</param>
/// <param name="env">The env the session started with.</param>
/// <param name="signals">The session's signal handling.</param>
/// <param name="startLiveness">Starts the session's check that its proxy (and proxy-dind) is ready
/// (<see cref="ProxyLiveness"/>), once the proxy has started; it runs until the agent's container has stopped. None
/// when null.</param>
/// <param name="clock">The clock the wait for proxy-dind is timed by.</param>
internal sealed class AgentRunner(
    SessionDir session,
    IReadOnlyDictionary<string, string> env,
    SessionSignals signals,
    TimeProvider clock,
    Func<IDisposable>? startLiveness = null)
{
    /// <summary>How long compose up of dind, healthy, may take: its health check allows a minute to start.</summary>
    private static readonly TimeSpan DindStartTimeout = TimeSpan.FromMinutes(3);

    /// <summary>How long proxy-dind has to be ready once started: start.sh waits up to a minute for dind's anchor.
    /// </summary>
    private static readonly TimeSpan ProxyDindReadyTimeout = TimeSpan.FromSeconds(90);

    /// <summary>How long to wait between looks at whether proxy-dind is ready.</summary>
    private static readonly TimeSpan ProxyDindReadyPoll = TimeSpan.FromMilliseconds(200);

    /// <summary>How long to wait between checks that the agent's container runs, before the proxy starts.</summary>
    private static readonly TimeSpan AgentStartPoll = TimeSpan.FromMilliseconds(200);

    /// <summary>How long compose up of the proxy may take.</summary>
    private static readonly TimeSpan ProxyStartTimeout = TimeSpan.FromMinutes(2);

    /// <summary>How long reading the proxy's logs may take.</summary>
    private static readonly TimeSpan ProxyLogsTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The most bytes of compose's or docker's output read.</summary>
    private const int OutputLimit = 64 * 1024;

    /// <summary>How many of the proxy's last log lines are looked through for errors.</summary>
    private const int ProxyLogTail = 50;

    /// <summary>The most of the proxy's error lines reported.</summary>
    internal const int MaxProxyErrorsShown = 10;

    /// <summary>
    /// Runs <paramref name="command"/> in the sandbox, starts its proxy once its container runs, and waits for it. The
    /// GitHub token, if there's one, and the user's [env] reach the agent as secrets.
    /// </summary>
    /// <returns>The agent's exit code, or 1 when it couldn't be started (reported).</returns>
    /// <remarks>A stop asked for before the start refuses it; one asked for after stops the child.</remarks>
    public int Run(
        IReadOnlyList<string> command,
        string? token,
        IReadOnlyList<KeyValuePair<string, string>> userEnv)
    {
        var compose = new ComposeClient(session, env);
        var startInfo = CreateStartInfo(compose, command, token, userEnv);
        try
        {
            if (signals.Stopping)
            {
                Out.WriteLine("stopped before the session started");
                return 1;
            }
            if (session.HasProxyDind && !StartProxyDind(compose))
                return 1;
            using var child = Proc.Start(startInfo);
            // Only a session pen worktree add and remove pause (SessionDir.NeedsFullCheck: of this Pen's, a docker
            // session) has its stop wait for their lock.
            var adminRuntimeDir = session.NeedsFullCheck ? session.RuntimeDir : null;
            signals.Track(session.Container, session.AttachGateFile, adminRuntimeDir,
                child, session.ProxyPausedMarker);
            // Disposed once the container has stopped, attached processes and all, before the teardown.
            using var liveness = StartProxy(compose, child) ? startLiveness?.Invoke() : null;
            var exitCode = Proc.ToExitCode(child.WaitForExitStatus());
            if (WaitForAttachedContainer() is { } agentExitCode)
                return agentExitCode;
            if (exitCode != 0 && !signals.Stopping)
            {
                ReportProxyErrors(session.ProxyContainer, ProxyLiveness.SessionProxyLabel);
                if (session.HasProxyDind)
                    ReportProxyErrors(session.ProxyDindContainer, ProxyLiveness.DindProxyLabel);
            }
            return exitCode;
        }
        catch (PenException error)
        {
            Out.Error(error.Message, error.Details, error.Hint);
            return 1;
        }
        finally
        {
            signals.Untrack();
        }
    }

    /// <summary>
    /// Adds the host's COLORTERM to the env the agent gets, unless the user's [env] sets it. Docker sets TERM=xterm on
    /// a session's terminal, so without it agents assume 16 colors and draw their truecolor accents with the terminal
    /// theme's nearest ANSI colors.
    /// </summary>
    /// <param name="userEnv">The user's [env].</param>
    /// <param name="getVariable">Reads a variable Pen was started with, or null if it isn't set.</param>
    /// <returns>The user's [env], with COLORTERM first when it's added.</returns>
    internal static IReadOnlyList<KeyValuePair<string, string>> WithHostTerminal(
        IReadOnlyList<KeyValuePair<string, string>> userEnv,
        Func<string, string?> getVariable)
    {
        const string name = "COLORTERM";
        if (getVariable(name) is not { Length: > 0 } value || userEnv.Any(entry => entry.Key == name))
            return userEnv;
        return [new(name, value), .. userEnv];
    }

    /// <summary>
    /// Waits for the container, once compose has exited, while it runs on with processes attached to it. Closing the
    /// session's terminal hangs up compose too, which exits at once and leaves the container running. The agent is
    /// stopped, unless a stop already did that, and the session ends when the container stops, as under compose.
    /// </summary>
    /// <returns>
    /// The container's exit status, which is the agent's, as compose would have given it; or null when there's nothing
    /// to wait for or the status couldn't be read, so the session ends with compose's. The status can't be read when
    /// the container was removed meanwhile, or when a signal ended the docker wait: it runs in Pen's foreground
    /// process group, so Ctrl-C or Ctrl-\ on a terminal still open ends it, and with it the session, whose teardown
    /// then removes the container under the attached processes.
    /// </returns>
    /// <remarks>
    /// The gate is probed first, so a session without attached processes ends with no docker call, as before.
    /// Compose's normal exit comes after its container has stopped and been removed (--rm), so it never waits here.
    /// A paused container (pen worktree add or remove pauses the repo's sessions) is waited for as a running one is.
    /// </remarks>
    private int? WaitForAttachedContainer()
    {
        if (!SessionSignals.IsAttached(session.AttachGateFile) || !IsRunningOrPaused(session.Container))
            return null;
        var startInfo = Proc.CreateStartInfo("docker", ["wait", session.Container]);
        startInfo.RedirectStandardOutput = startInfo.RedirectStandardError = true;
        using var wait = Proc.Start(startInfo);
        if (!signals.TrackContainerWait(wait))
        {
            try
            {
                wait.Kill();
            }
            catch (InvalidOperationException) { } // already exited
            wait.WaitForExit();
            return null;
        }
        // docker wait prints one line, the status or why it failed, so reading one stream to its end and then the
        // other can't block on a full pipe. What it says on failure isn't shown: the session has ended either way.
        var printed = wait.StandardOutput.ReadToEnd();
        wait.StandardError.ReadToEnd();
        var waited = wait.WaitForExitStatus();
        return waited.ExitCode == 0
            && int.TryParse(printed.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var status)
                ? status
                : null;
    }

    /// <summary>
    /// Checks whether the container runs or is paused, taking a failed query as no: teardown then reports it.
    /// </summary>
    private static bool IsRunningOrPaused(string container)
    {
        try
        {
            return Docker.IsRunningOrPaused(container);
        }
        catch (PenException)
        {
            return false;
        }
    }

    /// <summary>
    /// Starts the session's proxy once compose run has the agent's container running: the proxy joins its PID
    /// namespace, so it can't start before. If it can't start, says why and removes the agent's container, ending the
    /// session.
    /// </summary>
    /// <param name="compose">The session's compose calls.</param>
    /// <param name="child">compose run; once it has exited, or a stop is asked for, there's nothing to start.</param>
    /// <returns>Whether it started, and that was recorded.</returns>
    /// <remarks>The entrypoint waits for the proxy before the agent runs, so nothing gets out meanwhile.</remarks>
    private bool StartProxy(ComposeClient compose, Process child)
    {
        if (!WaitForAgentContainer(child))
            return false;
        var up = Proc.CaptureBytes(compose.CreateStartInfo(["up", "-d", "--no-deps", "proxy"]),
            limit: OutputLimit, timeout: ProxyStartTimeout);
        if (up is { End: CaptureEnd.Exited, ExitCode: 0 })
            return RecordProxyStarted();
        // The agent's container may have exited on its own meanwhile (its entrypoint failed, say), taking the PID
        // namespace the proxy joins with it. Then the proxy isn't what failed: the agent's own output says why, and
        // its exit status is the session's.
        if (HasAgentContainerGone(child))
            return false;
        var said = up.End == CaptureEnd.Exited
            ? Docker.DescribeError(Encoding.UTF8.GetString(up.Stderr))
            : "docker compose up didn't finish";
        Out.Error($"couldn't start the session's proxy, so the session is ending: {said}");
        Proc.Capture("docker", ["rm", "-f", session.Container]);
        return false;
    }

    /// <summary>
    /// Starts dind and its git filter, proxy-dind, in a docker session whose proxy runs the git filter, and waits for
    /// proxy-dind to be ready, before the agent starts: containers the agent starts in dind then find the filter, never
    /// the real git dirs, from the first. If either can't start, says why.
    /// </summary>
    /// <param name="compose">The session's compose calls.</param>
    /// <returns>Whether proxy-dind is ready: false when it isn't, or a stop was asked for; teardown removes what
    /// started.</returns>
    /// <remarks>compose run then finds dind running and healthy, as the agent's dependency, and leaves it.</remarks>
    private bool StartProxyDind(ComposeClient compose)
    {
        var dind = Proc.CaptureBytes(compose.CreateStartInfo(["up", "-d", "--wait", "--no-deps", "dind"]),
            limit: OutputLimit, timeout: DindStartTimeout);
        if (signals.Stopping)
        {
            Out.WriteLine("stopped before the session started");
            return false;
        }
        if (dind is not { End: CaptureEnd.Exited, ExitCode: 0 })
        {
            Out.Error("couldn't start the session's Docker-in-Docker daemon, so the session is ending: " +
                (dind.End == CaptureEnd.Exited
                    ? Docker.DescribeError(Encoding.UTF8.GetString(dind.Stderr))
                    : "docker compose up didn't finish"));
            return false;
        }
        var up = Proc.CaptureBytes(compose.CreateStartInfo(["up", "-d", "--no-deps", ProxyControl.DindService]),
            limit: OutputLimit, timeout: ProxyStartTimeout);
        if (signals.Stopping)
        {
            Out.WriteLine("stopped before the session started");
            return false;
        }
        if (up is not { End: CaptureEnd.Exited, ExitCode: 0 })
        {
            Out.Error("couldn't start the session's proxy-dind, so the session is ending: " +
                (up.End == CaptureEnd.Exited
                    ? Docker.DescribeError(Encoding.UTF8.GetString(up.Stderr))
                    : "docker compose up didn't finish"));
            return false;
        }
        try
        {
            File.WriteAllBytes(session.ProxyDindStartedMarker, []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Out.Error("couldn't record that the session's proxy-dind started, so the session is ending: " +
                Out.Describe(error));
            return false;
        }
        if (WaitForProxyDind() is { } problem)
        {
            if (signals.Stopping)
            {
                Out.WriteLine("stopped before the session started");
                return false;
            }
            Out.Error($"the session's proxy-dind isn't ready, so the session is ending: {problem}");
            ReportProxyErrors(session.ProxyDindContainer, ProxyLiveness.DindProxyLabel);
            return false;
        }
        return true;
    }

    /// <summary>Waits up to <see cref="ProxyDindReadyTimeout"/> for proxy-dind to say it's ready.</summary>
    /// <returns>Null once it's ready; otherwise what it said last, or why it couldn't be asked.</returns>
    private string? WaitForProxyDind()
    {
        using var control = ProxyControl.ForDind(session, env, clock);
        var started = clock.GetTimestamp();
        var problem = "it hasn't answered";
        while (!signals.Stopping)
        {
            try
            {
                var status = control.ReadStatus();
                if (status.Ready)
                    return null;
                problem = ProxyLiveness.Diagnose(status.Components, ProxyLiveness.DindProxyLabel).Text;
            }
            catch (PenException error)
            {
                problem = error.Message;
            }
            if (clock.GetElapsedTime(started) >= ProxyDindReadyTimeout)
                return problem;
            Retry.Wait(ProxyDindReadyPoll);
        }
        return "stopped before the session started";
    }

    /// <summary>
    /// Writes the session's <see cref="SessionDir.ProxyStartedMarker"/>, so a proxy container missing from now on
    /// counts as removed, not as one still to be created. If it can't be written, says why and removes the agent's
    /// container, ending the session: pen allow and pen deny would otherwise take a removed proxy as one yet to start.
    /// </summary>
    /// <returns>Whether it was written.</returns>
    private bool RecordProxyStarted()
    {
        try
        {
            File.WriteAllBytes(session.ProxyStartedMarker, []);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Out.Error(
                $"couldn't record that the session's proxy started, so the session is ending: {Out.Describe(error)}");
            Proc.Capture("docker", ["rm", "-f", session.Container]);
            return false;
        }
    }

    /// <summary>Tells whether the agent's container has stopped or gone, as compose run's exit shows too.</summary>
    /// <returns>True once compose run has exited or Docker shows the container isn't running; false while it runs,
    /// or when Docker can't say.</returns>
    private bool HasAgentContainerGone(Process child)
    {
        if (child.HasExited)
            return true;
        try
        {
            return !Docker.IsRunningOrPaused(session.Container);
        }
        catch (PenException)
        {
            return false;
        }
    }

    /// <summary>Waits until the agent's container runs.</summary>
    /// <returns>Whether it does: false once compose run has exited, or a stop is asked for.</returns>
    /// <remarks>Compose may first start dind and wait for it to be healthy. A docker ps that fails is tried again:
    /// compose run fails too if the daemon is gone.</remarks>
    private bool WaitForAgentContainer(Process child)
    {
        while (!child.HasExited && !signals.Stopping)
        {
            try
            {
                if (Docker.IsRunning(session.Container))
                    return true;
            }
            catch (PenException)
            {
                // Tried again below.
            }
            Retry.Wait(AgentStartPoll);
        }
        return false;
    }

    /// <summary>Reports the errors a proxy of the session logged, before teardown removes it.</summary>
    /// <param name="container">The proxy's container.</param>
    /// <param name="label">What it's called in the message.</param>
    private static void ReportProxyErrors(string container, string label)
    {
        try
        {
            var logs = Proc.CaptureBytes(
                Proc.CreateStartInfo("docker",
                    ["logs", "--tail", ProxyLogTail.ToString(CultureInfo.InvariantCulture), container]),
                limit: OutputLimit, timeout: ProxyLogsTimeout);
            if (logs is not { End: CaptureEnd.Exited, ExitCode: 0 })
                return;
            var errors = SelectProxyErrors(Encoding.UTF8.GetString(logs.Stdout), Encoding.UTF8.GetString(logs.Stderr));
            if (errors.Count > 0)
                Out.Note($"{label} reported:", [.. errors.Select(Out.Field)]);
        }
        catch (Exception error) when (error is PenException or IOException)
        {
            // The session's own error was already printed. A failed diagnostic must not change the exit code.
        }
    }

    /// <summary>Picks the errors out of the proxy's logs.</summary>
    /// <param name="stdout">pen-proxy's log: one JSON object per line.</param>
    /// <param name="stderr">What start.sh and the runtime wrote, which is only ever a failure.</param>
    /// <returns>
    /// The last <see cref="MaxProxyErrorsShown"/> of the messages logged as errors or worse, and of stderr's lines,
    /// stdout's first; unescaped, as the caller escapes them.
    /// </returns>
    internal static IReadOnlyList<string> SelectProxyErrors(string stdout, string stderr)
    {
        var errors = new List<string>();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (ReadLoggedError(line) is { } message)
                errors.Add(message);
        }
        errors.AddRange(stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return [.. errors.Skip(Math.Max(0, errors.Count - MaxProxyErrorsShown))];
    }

    /// <summary>Reads the message of a log line at level Error or Critical.</summary>
    /// <returns>The message, or null for another level or a line that isn't a log entry.</returns>
    private static string? ReadLoggedError(string line)
    {
        try
        {
            using var entry = JsonDocument.Parse(line);
            var root = entry.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("LogLevel", out var level) || level.ValueKind != JsonValueKind.String
                || level.GetString() is not ("Error" or "Critical")
                || !root.TryGetProperty("Message", out var message) || message.ValueKind != JsonValueKind.String)
            {
                return null;
            }
            return message.GetString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Creates the docker compose run of the agent, with the secrets in its env.</summary>
    /// <remarks>Secrets are passed by name only on the command line: their values are never on one.</remarks>
    private ProcessStartInfo CreateStartInfo(
        ComposeClient compose,
        IReadOnlyList<string> command,
        string? token,
        IReadOnlyList<KeyValuePair<string, string>> userEnv)
    {
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        if (token is not null)
            secrets["GH_TOKEN"] = token;
        foreach (var (name, value) in userEnv)
            secrets[name] = value;

        var runArgs = new List<string> { "run", "--rm", "--name", session.Container };
        if (!Native.IsATty(0) || !Native.IsATty(1))
            runArgs.Add("-T");
        foreach (var name in secrets.Keys)
            runArgs.AddRange(["-e", name]); // by name only: values never on a command line
        runArgs.Add("agent");
        runArgs.AddRange(command);

        return compose.CreateStartInfo(runArgs, secrets);
    }
}
