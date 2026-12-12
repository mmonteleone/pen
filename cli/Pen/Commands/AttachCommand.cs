using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Pen.CommandLine;
using Pen.Configuration;
using Pen.Platform;
using Pen.Projects;
using Pen.Sessions;
using Pen.Tools;

namespace Pen.Commands;

/// <summary>Runs pen attach: a command, or a shell, in a running session's agent container.</summary>
/// <param name="host">The host, whose runtime dirs hold the sessions.</param>
/// <param name="startDir">The directory pen attach was started in, which picks the session without --session.</param>
/// <param name="catalog">The recipes the user config's tools are read against.</param>
/// <param name="clock">The clock for ages, waits and recovery.</param>
/// <remarks>
/// <para>
/// It never reads the project's .pen/ or .git/, which the agent can write, to choose the session, its locks or its env:
/// the session is found by the PROJECT_DIR its own Pen recorded, its locks are taken from its runtime dir and that dir,
/// and the command gets the container's env (the session's GitHub token among it) and the [env] of the user config as
/// it is now. Ending an abandoned session checks .git/, as every command's recovery does.
/// </para>
/// <para>
/// Holding the session's project and worktree locks shared, it ends the project's abandoned sessions, checks that the
/// session is open, supports attaching and still has its own Pen, then takes the session's gate shared and an attach
/// file, so other Pens count it as attached, and docker execs the entrypoint's --attach once the container is running
/// and not paused. Once the command has exited, it releases the attach file and the gate, and ends the session if it's
/// then neither owned nor attached, as the last pen attach of a session whose Pen died.
/// </para>
/// </remarks>
internal sealed partial class AttachCommand(HostEnv host, StartDir startDir, RecipeCatalog catalog, TimeProvider clock)
{
    /// <summary>
    /// The keys docker exec detaches on, which it holds back while they're typed: an unlikely sequence, so Ctrl-P
    /// (docker's default, Ctrl-P Ctrl-Q) reaches the command at once. Only a lone Ctrl-@ waits for the next key.
    /// </summary>
    internal const string DetachKeys = "ctrl-@,ctrl-^,ctrl-],ctrl-_";

    /// <summary>How long a failed docker exec can have run and still be one Docker refused before it started.</summary>
    private static readonly TimeSpan RefusalTime = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How much further back than the docker exec's start, by the daemon's clock, its oldest buffered event must be
    /// for its events to show every exec created since: a margin for the daemon's clock, which a VM can step.
    /// </summary>
    private static readonly TimeSpan EventMargin = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan StatusPoll = TimeSpan.FromMilliseconds(200);

    /// <summary>How long a container whose command was killed is given to be seen stopped.</summary>
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(2);

    /// <summary>How many times the docker exec is started, when Docker refused the ones before as paused.</summary>
    private const int MaxStarts = 3;

    /// <summary>docker exec's exit code when the container's init stopped before the exec could start.</summary>
    private const int ContainerGone = 128;

    /// <summary>
    /// docker exec's exit code when the container stops or is removed under the command, which is SIGKILLed with it.
    /// </summary>
    /// <remarks>
    /// Only these two are taken for the session's end: a command that exits otherwise as the last thing attached to a
    /// session whose agent has exited stops the container itself, and its exit code is its own.
    /// </remarks>
    private const int KilledWithTheContainer = 137;

    /// <summary>Gets how pen attach starts handling signals, given the clock; tests use it to send them.</summary>
    internal Func<TimeProvider, AttachSignals> CreateSignals { get; init; } = signalClock => new(signalClock);

    /// <summary>Attaches to the session <paramref name="invocation"/> picks and runs its command there.</summary>
    /// <returns>
    /// The command's exit code, or attach's own failure's (reported) once it holds the session's locks.
    /// </returns>
    /// <exception cref="PenException">
    /// No session can be picked, its locks can't be taken, or ending the project's abandoned sessions failed.
    /// </exception>
    public int Run(AttachInvocation invocation)
    {
        var session = Select(invocation.SessionId);
        var projectDir = ReadProjectDir(session)
            ?? throw new PenException($"can't read where session {Out.Field(session.Id)} started");
        using var locks = SessionRegistry.TakeForSession(session.RuntimeDir, projectDir);
        if (FinishAbandoned(session, abandoned: false))
        {
            Out.WriteLine("stopped before the command started");
            return 1;
        }
        int exitCode;
        try
        {
            exitCode = AttachTo(session, projectDir, invocation.Command);
        }
        catch (PenException error)
        {
            Out.Error(error.Message, error.Details, error.Hint);
            exitCode = error.ExitCode;
        }
        EndIfAbandoned(session);
        return exitCode;
    }

    /// <summary>Ends the session's project's abandoned sessions, holding signals meanwhile.</summary>
    /// <param name="session">The attached session.</param>
    /// <param name="abandoned">
    /// Whether <paramref name="session"/> was found abandoned past other Pens' probes, so recovery waits out a probe of
    /// its session.lock.
    /// </param>
    /// <returns>Whether a hangup, Ctrl-C, Ctrl-\ or SIGTERM came meanwhile.</returns>
    /// <remarks>
    /// The signals are held, with nothing to pass them on to, so one doesn't cut a teardown and its Git check short,
    /// as a session's own Pen doesn't let them.
    /// </remarks>
    /// <exception cref="PenException">A session's writers can't be removed.</exception>
    private bool FinishAbandoned(SessionDir session, bool abandoned)
    {
        using var signals = CreateSignals(clock);
        _ = SessionRecovery.FinishAbandoned(session.ProjectKey, session.RuntimeDir, clock,
            abandoned ? session.Id : null);
        return signals.IsHolding;
    }

    /// <summary>Finds the session to attach to.</summary>
    /// <param name="sessionId">The --session value; null for the session running in the start dir.</param>
    /// <returns>The session, which is running.</returns>
    /// <exception cref="PenException">There's no such session, or more than one.</exception>
    internal SessionDir Select(string? sessionId)
    {
        var running = SessionRegistry.FindRunningEverywhere(host);
        if (sessionId is not null)
            return SelectById(running, sessionId);

        var dir = Native.RealPath(startDir.Get()) ?? throw new PenException(
            "can't resolve the current directory: it was removed, or a parent's permissions were changed",
            hint: "fix that or cd to the project, then try again");
        List<SessionDir> here = [];
        foreach (var session in running)
        {
            if (ReadProjectDir(session) is { } started && IsWithin(dir, started))
                here.Add(session);
        }
        return here switch
        {
            [var one] => one,
            [] => throw new PenException("no session is running here", hint: FindNoneHint(dir)),
            _ => throw new PenException($"{here.Count} sessions are running here:",
                details: [.. here.Select(DescribeSession)],
                hint: "pick one with pen attach --session <id>"),
        };
    }

    /// <summary>Finds the running session with the ID given, in any project.</summary>
    private SessionDir SelectById(IReadOnlyList<SessionDir> running, string sessionId)
    {
        var matches = running.Where(session => session.Id == sessionId).ToList();
        return matches switch
        {
            [var one] => one,
            [] => throw new PenException($"no session {Out.Field(sessionId)} is running",
                hint: "pen ps lists the sessions and their IDs, marking (pen exited) those pen attach can't reach"),
            _ => throw new PenException(
                $"sessions with the ID {Out.Field(sessionId)} are running in {matches.Count} projects:",
                details: [.. matches.Select(session => Out.Field(host.Display(ReadProjectDir(session) ?? "?")))],
                hint: "run pen attach without --session in the session's directory"),
        };
    }

    /// <summary>Says how to attach when no session runs in <paramref name="dir"/>.</summary>
    /// <remarks>
    /// Pen runs in its state dir, so a pane split off a session's pane in a terminal multiplexer such as herdr opens
    /// there, not in the project.
    /// </remarks>
    private string FindNoneHint(string dir) =>
        IsWithin(dir, host.StateRoot)
            ? "this is pen's state directory, where a new pane split off a session's opens: cd to the project, or " +
                "run pen attach --session <id> with an ID from pen ps"
            : "pen ps lists the running sessions; pen attach --session <id> attaches to one from any directory";

    /// <summary>Describes a session for a list to pick from: its ID, age and command.</summary>
    private string DescribeSession(SessionDir session)
    {
        var age = session.ReadStarted() is { } started
            ? PsCommand.FormatAge(clock.GetUtcNow().UtcDateTime - started)
            : "?";
        return $"{Out.Field(session.Id)}  {age}  {PsCommand.Describe(session.ReadCommand())}";
    }

    /// <summary>Checks that <paramref name="session"/> can be attached to, then attaches and runs a command.</summary>
    /// <returns>The command's exit code.</returns>
    /// <exception cref="PenException">The session can't be attached to, or docker exec can't be started.</exception>
    private int AttachTo(SessionDir session, string projectDir, IReadOnlyList<string> command)
    {
        var id = Out.Field(session.Id);
        if (!session.IsOpen())
            throw new PenException($"session {id} has ended");
        if (!File.Exists(session.AttachableMarker))
        {
            throw new PenException($"session {id} was started by an older pen, which doesn't let anything attach",
                hint: "restart it to attach");
        }
        if (!SessionRegistry.IsOwned(session))
        {
            throw new PenException($"session {id} can't be attached to: its pen has exited",
                hint: $"once no shells are attached to it, run pen true in {Out.Field(host.Display(projectDir))} " +
                    "to end it");
        }

        // An IsHeld probe by another Pen holds the gate exclusive for a moment; a take that outlasts that means the
        // session is ending. The gate is never created here: a missing one means it has ended.
        using var gate = FileLock.TryTakeExistingPastProbes(session.AttachGateFile, exclusive: false, clock, out _)
            ?? throw new PenException($"session {id} is ending");
        using var attachFile = CreateAttachFile(session);
        CheckRunning(session, waitForUnpause: false);

        var workDir = ChooseWorkDir(projectDir);
        var env = AgentRunner.WithHostTerminal(ReadUserEnv(), host.GetVariable);
        return Exec(session, attachFile.Id, workDir, env, command.Count > 0
            ? command
            : InteractiveShell.For(host.GetVariable("SHELL")));
    }

    /// <summary>Makes this pen attach's attach file in the session's attach dir.</summary>
    /// <exception cref="PenException">
    /// The attach dir is gone, as the session has ended, or the file can't be made there.
    /// </exception>
    private static AttachFile CreateAttachFile(SessionDir session)
    {
        try
        {
            return AttachFile.Create(session);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Opening a lock file in a dir that's gone fails with a plain IOException.
            if (error is DirectoryNotFoundException or FileNotFoundException || !Directory.Exists(session.AttachDir))
                throw new PenException($"session {Out.Field(session.Id)} has ended");
            throw new PenException(
                $"couldn't make an attach file in session {Out.Field(session.Id)}: {Out.Describe(error)}");
        }
    }

    /// <summary>
    /// Checks that the session's container is running and not paused, so the docker exec can start in it, holding
    /// worktree-admin.lock shared for a session pen worktree add and remove pause
    /// (<see cref="SessionDir.NeedsFullCheck"/>).
    /// </summary>
    /// <param name="session">The session.</param>
    /// <param name="waitForUnpause">
    /// Whether a paused container is waited for, up to <see cref="SessionPause.LockWait"/>.
    /// </param>
    /// <exception cref="PenException">It isn't running, or is paused (still, when waited for).</exception>
    private void CheckRunning(SessionDir session, bool waitForUnpause)
    {
        var started = clock.GetTimestamp();
        while (true)
        {
            bool paused;
            using (session.NeedsFullCheck ? SessionPause.TakeShared(session.RuntimeDir, clock, "not attaching") : null)
            {
                if (Docker.IsRunning(session.Container))
                    return;
                paused = Docker.IsPaused(session.Container);
                // Unpaused between the two queries.
                if (!paused && Docker.IsRunning(session.Container))
                    return;
            }
            if (!paused)
            {
                throw new PenException($"session {Out.Field(session.Id)} isn't running: it's starting or ending",
                    hint: "try again in a moment");
            }
            // A pause its pen, killed since, left is never undone: no use waiting.
            if (!waitForUnpause || clock.GetElapsedTime(started) > SessionPause.LockWait
                || ProxyLiveness.IsPauseLeft(session, clock))
            {
                // Its own pen unpauses it once its proxy is ready again.
                throw ProxyLiveness.RefusePaused(session, $"session {Out.Field(session.Id)} is paused", clock)
                    ?? new PenException($"session {Out.Field(session.Id)} is paused",
                        hint: $"docker unpause {session.Container} lets it carry on; then try again");
            }
            Retry.Wait(StatusPoll);
        }
    }

    /// <summary>
    /// Docker execs the entrypoint's --attach in the session's container, with the user's [env] by name, and waits for
    /// it, passing signals on meanwhile.
    /// </summary>
    /// <returns>
    /// The docker exec's exit code, which is the command's; or, when that exit was the docker exec's own reaction to a
    /// signal pen attach got meanwhile, or pen attach's stop of it after a SIGHUP or SIGTERM (see
    /// <see cref="AttachOutcome.Decide"/>), 128 plus the first such signal's number, with a warning that the command
    /// may still be running. 1 when a signal came before the command started, which then never does.
    /// </returns>
    /// <remarks>
    /// A docker exec Docker refused because the container was paused after the check (pen worktree add pauses the
    /// repo's sessions) is started again once it's unpaused, unless a signal came since it started; one that may have
    /// started never is. Each start's signals are its own.
    /// </remarks>
    private int Exec(
        SessionDir session,
        string attachId,
        string workDir,
        IReadOnlyList<KeyValuePair<string, string>> env,
        IReadOnlyList<string> command)
    {
        var terminal = Native.IsATty(0) && Native.IsATty(1);
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in env)
            secrets[name] = value;
        var args = CreateExecArgs(session.Container, attachId, workDir, secrets.Keys, terminal, command);
        var id = Out.Field(session.Id);

        using var signals = CreateSignals(clock);
        for (var start = 1; ; start++)
        {
            if (signals.IsHolding)
            {
                Out.WriteLine("stopped before the command started");
                return 1;
            }
            var started = clock.GetTimestamp();
            IReadOnlyList<PosixSignal> got;
            AttachOutcome outcome;
            bool passedOn;
            using (var client = Proc.Start(Proc.CreateStartInfo("docker", args, secrets)))
            {
                signals.Track(session.Container, session.NeedsFullCheck ? session.RuntimeDir : null, attachId, client,
                    started);
                var status = client.WaitForExitStatus();
                (got, var killed) = signals.Untrack(status);
                outcome = AttachOutcome.Decide(got, killed, Proc.ToExitCode(status));
                // An exit code that's the command's shows it has ended, or never started: nothing more to pass on.
                passedOn = signals.FinishForwarding(giveUp: outcome.Interruption is null);
            }
            if (outcome.Interruption is { } interruption)
            {
                var name = AttachSignals.NameOf(interruption);
                Out.Warning(passedOn
                    ? $"pen attach got SIG{name}, which was passed on; the command may still be running in session {id}"
                    : $"pen attach got SIG{name}, which couldn't be passed on; the command may still be running in " +
                        $"session {id}");
                return outcome.ExitCode;
            }
            var exitCode = outcome.ExitCode;
            if (exitCode == 0)
                return 0;
            if (exitCode == 1 && start < MaxStarts && WasRefusedAsPaused(session.Container, attachId, started))
            {
                // The signal never reached a command, which isn't started now.
                if (got.Count > 0)
                {
                    Out.WriteLine("stopped before the command started");
                    return 1;
                }
                Out.WriteLine($"session {id} was paused as the command started; starting it once the session is " +
                    "unpaused");
                CheckRunning(session, waitForUnpause: true);
                continue;
            }
            if (exitCode is ContainerGone or KilledWithTheContainer && HasStopped(session.Container))
                Out.Error($"session {id} ended");
            return exitCode;
        }
    }

    /// <summary>Builds docker's arguments for the exec of the entrypoint's --attach.</summary>
    /// <param name="container">The session's agent container.</param>
    /// <param name="attachId">The attach's ID.</param>
    /// <param name="workDir">The command's working directory, in the project mount.</param>
    /// <param name="names">The variables passed by name, whose values are in docker's own env.</param>
    /// <param name="terminal">Whether stdin and stdout are a terminal, so the command gets one (-t).</param>
    /// <param name="command">The command and its arguments.</param>
    /// <remarks>
    /// As root (-u 0), since the entrypoint drops to the agent's user itself, and by its full path, since docker exec
    /// looks a bare name up on the container's PATH, which the user's [env] can set. Values are never on the command
    /// line.
    /// </remarks>
    internal static IReadOnlyList<string> CreateExecArgs(
        string container,
        string attachId,
        string workDir,
        IEnumerable<string> names,
        bool terminal,
        IReadOnlyList<string> command)
    {
        List<string> args = ["exec", "-i"];
        if (terminal)
            args.Add("-t");
        args.AddRange(["-u", "0", "-w", workDir, "--detach-keys", DetachKeys]);
        foreach (var name in names)
            args.AddRange(["-e", name]);
        args.AddRange([container, SessionSignals.EntrypointPath, "--attach", attachId, "--", .. command]);
        return args;
    }

    /// <summary>
    /// Tells whether a docker exec started at <paramref name="started"/> that failed with 1 was refused because the
    /// container is paused, before it was created: it's paused now, and the daemon's events have no creation of it.
    /// </summary>
    /// <returns>False whenever that can't be established, so a command that may have run is never run again.</returns>
    /// <remarks>
    /// The exit code can't tell: Docker's refusal and a command's own failure both give 1. The events are read up to
    /// the daemon's own time, which a VM's clock can make differ from the host's.
    /// </remarks>
    private bool WasRefusedAsPaused(string container, string attachId, long started)
    {
        if (clock.GetElapsedTime(started) > RefusalTime)
            return false;
        try
        {
            if (!Docker.IsPaused(container))
                return false;
            var info = Proc.Capture("docker", ["info", "--format", "{{.SystemTime}}"]);
            var now = info.StandardOutput.Trim();
            if (info.ExitStatus.ExitCode != 0 || !TryParseDaemonTime(now, out var daemonTime))
                return false;
            // Measured once the daemon's time is known, so the window starts before the docker exec did.
            var windowStart = daemonTime - clock.GetElapsedTime(started) - EventMargin;
            // Every event the daemon still has, from the oldest: a Unix time of 0 would mean none at all.
            var events = Proc.CaptureBytes(
                Proc.CreateStartInfo("docker",
                    ["events", "--since", "1", "--until", now, "--format", "{{.TimeNano}} {{.Action}}"]),
                limit: 1 << 20, timeout: TimeSpan.FromSeconds(10));
            if (events is not { End: CaptureEnd.Exited, ExitCode: 0 })
                return false;
            return ShowNoCreation(Encoding.UTF8.GetString(events.Stdout), attachId, windowStart);
        }
        catch (PenException)
        {
            return false;
        }
    }

    /// <summary>
    /// Checks that the daemon's events, as docker events gives them with each one's time in nanoseconds first, show
    /// that no exec of attach <paramref name="attachId"/> was created since <paramref name="windowStart"/>.
    /// </summary>
    /// <returns>
    /// True if the oldest event is from <paramref name="windowStart"/> or before, and no event is that exec's creation.
    /// </returns>
    /// <remarks>
    /// The daemon keeps only its latest events (256), dropping the oldest, so an exec's creation may be gone from
    /// them. One from before the window, still there, shows that none in it were dropped.
    /// </remarks>
    internal static bool ShowNoCreation(string events, string attachId, DateTimeOffset windowStart)
    {
        var oldest = events.AsSpan(0, Math.Max(events.IndexOf(' ', StringComparison.Ordinal), 0));
        if (!long.TryParse(oldest, NumberStyles.None, CultureInfo.InvariantCulture, out var oldestNanos)
            || oldestNanos > (windowStart - DateTimeOffset.UnixEpoch).Ticks * 100)
        {
            return false;
        }
        return !events.Contains($" --attach {attachId} --", StringComparison.Ordinal);
    }

    /// <summary>Parses the daemon's clock as docker info gives it (RFC 3339, to the nanosecond).</summary>
    private static bool TryParseDaemonTime(string text, out DateTimeOffset time) =>
        DateTimeOffset.TryParse(FractionalSeconds().Replace(text, ""), CultureInfo.InvariantCulture,
            DateTimeStyles.None, out time);

    [GeneratedRegex(@"\.[0-9]+(?=[Z+-]|$)")]
    private static partial Regex FractionalSeconds();

    /// <summary>Chooses the command's working directory.</summary>
    /// <returns>
    /// The start dir when it's in <paramref name="projectDir"/>, which is mounted at the same path; otherwise that.
    /// </returns>
    private string ChooseWorkDir(string projectDir) =>
        startDir.Dir is { } dir && Native.RealPath(dir) is { } real && IsWithin(real, projectDir) ? real : projectDir;

    /// <summary>Reads the user's [env] from the user config as it is now.</summary>
    /// <returns>The variables; none, with a warning, when the user config can't be read.</returns>
    private IReadOnlyList<KeyValuePair<string, string>> ReadUserEnv()
    {
        try
        {
            return ConfigLoader.LoadUser(host.ConfigDir, host.Display(host.ConfigDir), catalog).Env;
        }
        catch (Exception error) when (error is PenException or IOException or UnauthorizedAccessException)
        {
            var reason = error is PenException refusal ? refusal.Message : Out.Describe(error);
            Out.Warning($"attaching without the [env] in {host.Display(host.UserConfigPath)}, which can't be used",
                details: [reason], hint: "fix it for the next pen attach");
            return [];
        }
    }

    /// <summary>Ends the session's project's abandoned sessions if the session is open but no longer running.</summary>
    /// <remarks>
    /// <para>
    /// Run with the project and worktree locks still held, once this pen attach has released its attach file and
    /// gate: the last pen attach of a session whose Pen died ends it, as pen true would. A failure is reported, and
    /// leaves the command's exit code as pen attach's.
    /// </para>
    /// <para>
    /// Another Pen's probe of whether the session is running holds session.lock or the gate exclusive for a moment,
    /// which a single probe of either would take for a holder. So another pen attach still running is found by its
    /// attach file, which probes take shared, and a probe holding session.lock is waited out, both here and by the
    /// recovery that ends the session; recovery also waits out one holding the gate.
    /// </para>
    /// </remarks>
    private void EndIfAbandoned(SessionDir session)
    {
        if (!session.IsOpen() || AttachFile.CountHeld(session) > 0
            || SessionRegistry.IsOwnedPastProbes(session, clock))
        {
            return;
        }
        try
        {
            _ = FinishAbandoned(session, abandoned: true);
        }
        catch (PenException error)
        {
            Out.Error(error.Message, error.Details, error.Hint);
        }
    }

    /// <summary>
    /// Checks whether <paramref name="container"/> has stopped, or does within <see cref="StopWait"/>: docker exec can
    /// report the command killed before Docker reports the container stopped.
    /// </summary>
    private bool HasStopped(string container)
    {
        var started = clock.GetTimestamp();
        while (IsRunningOrPaused(container))
        {
            if (clock.GetElapsedTime(started) > StopWait)
                return false;
            Retry.Wait(StatusPoll);
        }
        return true;
    }

    /// <summary>
    /// Checks whether the container runs or is paused, taking a failed query as yes, so Docker's own message stands.
    /// </summary>
    private static bool IsRunningOrPaused(string container)
    {
        try
        {
            return Docker.IsRunningOrPaused(container);
        }
        catch (PenException)
        {
            return true;
        }
    }

    /// <summary>Reads the dir <paramref name="session"/> started in, as its Pen recorded it.</summary>
    /// <returns>The dir, a real path, or null if it can't be read.</returns>
    private static string? ReadProjectDir(SessionDir session)
    {
        try
        {
            return session.ReadEnv().TryGetValue("PROJECT_DIR", out var dir) && dir.Length > 0 ? dir : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Checks whether <paramref name="path"/> is <paramref name="dir"/> or in it; both real paths.</summary>
    private static bool IsWithin(string path, string dir) =>
        path == dir || path.StartsWith(dir.TrimEnd('/') + "/", StringComparison.Ordinal);
}
