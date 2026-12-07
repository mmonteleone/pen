using System.Diagnostics;
using System.Globalization;
using System.Text;
using Pen.Egress;
using Pen.Platform;

namespace Pen.Sessions;

/// <summary>Runs a session's agent: the docker compose run of its command, with the secrets in its env.</summary>
internal sealed class AgentRunner(SessionDir session, IReadOnlyDictionary<string, string> env, SessionSignals signals)
{
    /// <summary>
    /// Runs <paramref name="command"/> in the sandbox and waits for it, trimming the proxy log. The GitHub token, if
    /// there's one, and the user's [env] reach the agent as secrets.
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
            using var child = Proc.Start(startInfo);
            signals.Track(session.Container, session.AttachGateFile, session.RuntimeDir, child);
            using var trimmer = ProxyLogTrimmer.Start(session, env);
            var exitCode = Proc.ToExitCode(child.WaitForExitStatus());
            if (WaitForAttachedContainer() is { } agentExitCode)
                return agentExitCode;
            if (exitCode != 0 && !signals.Stopping)
                ReportExitedProxy(compose);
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

    /// <summary>Reports Squid's stderr before teardown removes an exited proxy.</summary>
    private static void ReportExitedProxy(ComposeClient compose)
    {
        try
        {
            var timeout = TimeSpan.FromSeconds(2);
            var container = Proc.CaptureBytes(
                compose.CreateStartInfo(["ps", "--all", "--status", "exited", "--quiet", "proxy"]),
                limit: 256, timeout: timeout);
            if (container is not { End: CaptureEnd.Exited, ExitCode: 0 })
                return;
            var id = Encoding.UTF8.GetString(container.Stdout).Trim();
            if (id.Length == 0 || !id.All(char.IsAsciiHexDigit))
                return;

            // The image streams its access log to stdout. Report only Squid's own diagnostics from stderr.
            var logs = Proc.CaptureBytes(Proc.CreateStartInfo("docker", ["logs", "--tail", "30", id]),
                limit: 16_384, timeout: timeout);
            if (logs is { End: CaptureEnd.Exited, ExitCode: 0 }
                && Encoding.UTF8.GetString(logs.Stderr).Trim() is { Length: > 0 } error)
            {
                Out.Note("Squid proxy diagnostics:", [.. error.Split('\n').Select(line => line.TrimEnd('\r'))]);
            }
        }
        catch (Exception error) when (error is PenException or IOException)
        {
            // The Compose error was already printed. A failed diagnostic must not change the exit code.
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
