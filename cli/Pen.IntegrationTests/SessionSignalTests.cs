namespace Pen.IntegrationTests;

/// <summary>How signals end a session or reach its agent: SIGTERM to pen, a closed terminal, Ctrl-C and
/// Ctrl-\, without a terminal, signals that reach the container, and SIGHUP and SIGTERM to pen while a process is
/// attached to the session.</summary>
public sealed class SessionSignalTests(SessionSignalTests.Fixture fixture) : IClassFixture<SessionSignalTests.Fixture>
{
    private const string WaitMessage =
        "1 attached shell is still running; waiting for it to exit (Ctrl-C ends the session now)";

    [Fact(DisplayName = "SIGTERM: pen removes the container and tears down the stack")]
    public void SigtermTearsDownTheStack() => Assert.Equal(0, fixture.ContainersAfterTerm);

    [Fact(DisplayName = "closing the terminal ends the session")]
    public void HangupEndsTheSession() =>
        Assert.True(
            fixture.Hangup.Text.Contains("AFTER-HANGUP", StringComparison.Ordinal), fixture.Hangup.Describe());

    [Fact(DisplayName = "...within 10 s")]
    public void HangupEndsItWithinTenSeconds() =>
        Assert.True(fixture.Hangup.AfterHangupSeconds < 10, fixture.Hangup.Describe());

    [Fact(DisplayName = "...with the container removed and the stack down")]
    public void HangupTakesTheStackDown() => Assert.Equal(0, fixture.ContainersAfterHangup);

    [Fact(DisplayName = "Ctrl-C reaches the agent, not pen")]
    public void CtrlCReachesTheAgent() =>
        Assert.True(fixture.Keys.Text.Contains("GOT-INT", StringComparison.Ordinal), fixture.Keys.Describe());

    [Fact(DisplayName = "Ctrl-\\ reaches the agent, not pen")]
    public void CtrlBackslashReachesTheAgent() =>
        Assert.True(fixture.Keys.Text.Contains("GOT-QUIT", StringComparison.Ordinal), fixture.Keys.Describe());

    [Fact(DisplayName = "...and the session carries on to a normal exit")]
    public void SessionCarriesOn() =>
        Assert.True(
            fixture.Keys.Text.Contains("DONE", StringComparison.Ordinal)
                && fixture.Keys.Text.Contains("EXIT 0", StringComparison.Ordinal),
            fixture.Keys.Describe());

    [Theory(DisplayName = "without a terminal, a signal sent to the container (docker kill -s) reaches the agent once, "
        + "also when it has left the process group (setsid)")]
    [InlineData("", "INT")]
    [InlineData("", "QUIT")]
    [InlineData("", "TERM")]
    [InlineData("", "HUP")]
    [InlineData("", "ALRM")]
    [InlineData("", "RTMIN+3")]
    [InlineData("setsid", "INT")]
    [InlineData("setsid", "QUIT")]
    [InlineData("setsid", "TERM")]
    [InlineData("setsid", "HUP")]
    [InlineData("setsid", "ALRM")]
    [InlineData("setsid", "RTMIN+3")]
    public void ASignalToTheContainerReachesTheAgent(string wrapper, string signal)
    {
        var session = fixture.Forwarded[wrapper];
        Assert.True(session.StdoutLines.Count(line => line == $"GOT-{signal}") == 1, session.Describe());
    }

    [Theory(DisplayName = "...and the agent carries on to its own exit code")]
    [InlineData("")]
    [InlineData("setsid")]
    public void TheAgentCarriesOnAfterForwardedSignals(string wrapper) =>
        Assert.True(fixture.Forwarded[wrapper].ExitCode == 2, fixture.Forwarded[wrapper].Describe());

    [Fact(DisplayName = "with a process attached, a hangup to pen stops only the agent, which gets one SIGHUP")]
    public void AHangupWhileAttachedStopsOnlyTheAgent() =>
        Assert.True(
            fixture.AgentStoppedByHangup
                && fixture.Owner.StdoutLines.Count(line => line == "AGENT-HUP") == 1,
            fixture.Owner.Describe());

    [Fact(DisplayName = "...while the attached process, the container and pen carry on")]
    public void TheAttachedProcessOutlivesTheHangup() =>
        Assert.True(fixture.UpAfterHangup, fixture.Owner.Describe());

    [Fact(DisplayName = "...and a second hangup ends everything and takes the stack down")]
    public void ASecondHangupEndsEverything() =>
        Assert.True(
            fixture.OwnersAttach.ExitCode == 137 && fixture.ContainersAfterSecondHangup == 0
                && fixture.OwnersSessionClosed,
            $"containers left: {fixture.ContainersAfterSecondHangup}; session closed: "
                + $"{fixture.OwnersSessionClosed}; {fixture.OwnersAttach.Describe()}; {fixture.Owner.Describe()}");

    [Fact(DisplayName = "with a process attached and a --docker session paused, as pen worktree add pauses it, a "
        + "hangup to pen waits for the unpause, leaving the container, the attached process and pen running")]
    public void AHangupWhilePausedWaitsForTheUnpause() =>
        Assert.True(fixture.PausedStopWaited && fixture.UpWhilePaused, fixture.Paused.Describe());

    [Fact(DisplayName = "...then stops only the agent, while the attached process, the container and pen carry on")]
    public void AfterTheUnpauseTheHangupStopsOnlyTheAgent() =>
        Assert.True(
            fixture.PausedAgentStopped && fixture.UpAfterUnpause
                && fixture.Paused.StdoutLines.Count(line => line == "AGENT-HUP") == 1,
            fixture.Paused.Describe());

    [Fact(DisplayName = "...and a second hangup ends everything and takes the stack down")]
    public void ASecondHangupAfterTheUnpauseEndsEverything() =>
        Assert.True(
            fixture.PausedsAttach.ExitCode == 137 && fixture.ContainersAfterPaused == 0,
            $"containers left: {fixture.ContainersAfterPaused}; {fixture.PausedsAttach.Describe()}; "
                + fixture.Paused.Describe());

    [Fact(DisplayName = "on a terminal, with a process attached, SIGTERM to pen stops an interactive bash login shell "
        + "agent, which ignores SIGTERM itself, and the session waits for the attached process")]
    public void SigtermWhileAttachedStopsAnInteractiveShell() =>
        Assert.True(
            fixture.ShellStopped && fixture.UpAfterShellStopped
                && fixture.Terminal.Text.Contains(WaitMessage, StringComparison.Ordinal),
            fixture.Terminal.Describe());

    [Fact(DisplayName = "...and a hangup then ends everything and takes the stack down")]
    public void AHangupAfterSigtermEndsEverything() =>
        Assert.True(
            fixture.TerminalsAttach.ExitCode == 137 && fixture.ContainersAfterTerminal == 0
                && fixture.Terminal is { TimedOut: false, ExitCode: not null },
            $"containers left: {fixture.ContainersAfterTerminal}; {fixture.TerminalsAttach.Describe()}; "
                + fixture.Terminal.Describe());

    [Fact(DisplayName = "on a terminal, with a process attached, closing the terminal stops an interactive bash login "
        + "shell agent, while the attached process, the container and pen carry on")]
    public void ClosingTheTerminalWhileAttachedStopsOnlyTheAgent() =>
        Assert.True(
            fixture.ClosedShellStopped && fixture.UpAfterClose,
            $"stopped: {fixture.ClosedShellStopped}; up: {fixture.UpAfterClose}; {fixture.ClosedsAttach.Describe()}; "
                + fixture.Closed.Describe());

    [Fact(DisplayName = "...and a hangup then ends everything and takes the stack down")]
    public void AHangupAfterClosingTheTerminalEndsEverything() =>
        Assert.True(
            fixture.ClosedsAttach.ExitCode == 137 && fixture.ContainersAfterClose == 0 && fixture.ClosedPenExited,
            $"containers left: {fixture.ContainersAfterClose}; {fixture.ClosedsAttach.Describe()}; "
                + fixture.Closed.Describe());

    [Fact(DisplayName = "on a terminal, with a process attached, after the terminal is closed the session waits "
        + "for the attached process")]
    public void AfterClosingTheTerminalTheSessionWaitsForTheAttachedProcess() =>
        Assert.True(
            fixture.DetachedAgentStopped && fixture.UpAfterDetachedClose,
            $"stopped: {fixture.DetachedAgentStopped}; up: {fixture.UpAfterDetachedClose}; "
                + $"{fixture.DetachedAttach.Describe()}; {fixture.DetachedTerminal.Describe()}");

    [Fact(DisplayName = "...and once it exits, pen ends the session with the agent's exit code and takes the stack "
        + "down")]
    public void OnceTheAttachedProcessExitsTheSessionEndsWithTheAgentsExitCode() =>
        Assert.True(
            fixture.DetachedPenStatus == "5" && fixture.ContainersAfterDetach == 0 && fixture.DetachedSessionClosed
                && fixture.DetachedAttach.ExitCode == 0,
            $"pen's status: {fixture.DetachedPenStatus ?? "(still running)"}; containers left: "
                + $"{fixture.ContainersAfterDetach}; session closed: {fixture.DetachedSessionClosed}; "
                + $"{fixture.DetachedAttach.Describe()}; {fixture.DetachedTerminal.Describe()}");

    [Fact(DisplayName = "closing the terminal of a shell running pen, with nothing attached, ends the session within "
        + "10 s and takes the stack down")]
    public void ClosingAShellsTerminalEndsTheSession() =>
        Assert.True(
            fixture.PlainClosedPenExited && fixture.ContainersAfterPlainClose == 0,
            $"pen exited: {fixture.PlainClosedPenExited}; containers left: {fixture.ContainersAfterPlainClose}; "
                + fixture.PlainClosed.Describe());

    /// <summary>Sends SIGTERM to a running pen, hangs up the terminal of another, and types Ctrl-C and Ctrl-\ into
    /// a third, recording what each leaves; then, without a terminal, sends signals to the container of an agent in
    /// the entrypoint's process group and of one that left it. Then it stops sessions with a process attached, holding
    /// the session's gate as pen attach does: twice each (once while the session is paused), or by closing the
    /// terminal of the shell that runs pen and letting the attached process exit. Last, it closes such a terminal with
    /// nothing attached.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

        /// <summary>How long a stop that shouldn't end the session is given to show that it doesn't.</summary>
        private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(3);

        internal int ContainersAfterTerm { get; private set; }

        internal PtyResult Hangup { get; private set; } = null!;

        internal int ContainersAfterHangup { get; private set; }

        internal PtyResult Keys { get; private set; } = null!;

        /// <summary>Gets the sessions whose containers were sent signals, by the agent's wrapper: none, or
        /// setsid.</summary>
        internal Dictionary<string, CommandResult> Forwarded { get; } = [];

        /// <summary>Gets whether the session showed the wait message after the first hangup: its agent had
        /// exited.</summary>
        internal bool AgentStoppedByHangup { get; private set; }

        /// <summary>Gets whether, a few seconds after that, the attached process, the container and pen all still
        /// ran.</summary>
        internal bool UpAfterHangup { get; private set; }

        /// <summary>Gets the pen that had the two hangups.</summary>
        internal CommandResult Owner { get; private set; } = null!;

        internal CommandResult OwnersAttach { get; private set; } = null!;

        internal int ContainersAfterSecondHangup { get; private set; }

        /// <summary>Gets whether the session's compose.yaml was gone after the second hangup: it was ended.</summary>
        internal bool OwnersSessionClosed { get; private set; }

        /// <summary>Gets whether pen said it was waiting for the paused session after the hangup.</summary>
        internal bool PausedStopWaited { get; private set; }

        /// <summary>Gets whether, a few seconds after that, the attached process, the container and pen all still
        /// ran.</summary>
        internal bool UpWhilePaused { get; private set; }

        /// <summary>Gets whether the session showed the wait message once unpaused: its agent had exited.</summary>
        internal bool PausedAgentStopped { get; private set; }

        internal bool UpAfterUnpause { get; private set; }

        /// <summary>Gets the pen that was hung up while paused.</summary>
        internal CommandResult Paused { get; private set; } = null!;

        internal CommandResult PausedsAttach { get; private set; } = null!;

        internal int ContainersAfterPaused { get; private set; }

        /// <summary>Gets whether the interactive shell agent exited after SIGTERM to pen: the session was
        /// ending.</summary>
        internal bool ShellStopped { get; private set; }

        internal bool UpAfterShellStopped { get; private set; }

        internal PtyResult Terminal { get; private set; } = null!;

        internal CommandResult TerminalsAttach { get; private set; } = null!;

        internal int ContainersAfterTerminal { get; private set; }

        /// <summary>Gets whether the interactive shell agent exited after its terminal was closed.</summary>
        internal bool ClosedShellStopped { get; private set; }

        /// <summary>Gets whether, a few seconds after that, the attached process, the container and pen all still
        /// ran.</summary>
        internal bool UpAfterClose { get; private set; }

        internal PtyResult Closed { get; private set; } = null!;

        /// <summary>Gets whether pen exited after the hangup that followed the closed terminal.</summary>
        internal bool ClosedPenExited { get; private set; }

        internal CommandResult ClosedsAttach { get; private set; } = null!;

        internal int ContainersAfterClose { get; private set; }

        /// <summary>Gets whether the agent exited after the terminal was closed with a process attached.</summary>
        internal bool DetachedAgentStopped { get; private set; }

        /// <summary>Gets whether, a few seconds after that, the attached process, the container and pen all still
        /// ran.</summary>
        internal bool UpAfterDetachedClose { get; private set; }

        internal CommandResult DetachedAttach { get; private set; } = null!;

        /// <summary>Gets pen's exit status once the attached process had exited, or null if pen didn't
        /// exit.</summary>
        internal string? DetachedPenStatus { get; private set; }

        internal PtyResult DetachedTerminal { get; private set; } = null!;

        internal int ContainersAfterDetach { get; private set; }

        internal bool DetachedSessionClosed { get; private set; }

        internal PtyResult PlainClosed { get; private set; } = null!;

        /// <summary>Gets whether pen exited within 10 s of its shell's terminal being closed.</summary>
        internal bool PlainClosedPenExited { get; private set; }

        internal int ContainersAfterPlainClose { get; private set; }

        protected override void Prepare()
        {
            var session = Track(Cli.Start("run", "sleep", "120"));
            if (!Polling.WaitForContainer($"^{Key}-.*-agent$"))
                throw new InvalidOperationException($"session didn't start: {session.OutputSoFar}");
            session.Signal("TERM");
            session.WaitForExit();
            ContainersAfterTerm = Docker.CountContainers(Key);

            Hangup = new Pty { HangupOn = "READY" }.Run(Cli, "run", "bash", "-c", "echo READY; sleep 60");
            ContainersAfterHangup = Docker.CountContainers(Key);

            // (bash ends a loop whose child dies of the signal, so each signal gets its own loop.)
            Keys = new Pty().SendOn("READY1", "\\x03").SendOn("READY2", "\\x1c").Run(Cli, "run", "bash", "-c", """
                trap "echo GOT-INT" INT; trap "echo GOT-QUIT" QUIT; wait_a_bit() { for i in $(seq 25); do sleep 0.2; done; }; echo READY1; wait_a_bit; echo READY2; wait_a_bit; echo DONE
                """);

            foreach (var wrapper in new[] { "", "setsid" })
                Forwarded[wrapper] = RunWithForwardedSignals(wrapper);

            HangUpTwiceWhileAttached();
            HangUpWhilePausedAndAttached();
            StopAShellOnATerminalWhileAttached();
            CloseATerminalWhileAttached();
            CloseATerminalThenDetach();
            CloseAShellsTerminalWithNothingAttached();
        }

        /// <summary>On a terminal, runs pen from a shell with an agent that exits 5 on SIGHUP, attaches a process,
        /// closes the terminal and then, once the agent has exited, lets the attached process exit.</summary>
        private void CloseATerminalThenDetach()
        {
            var statusFile = Path.Combine(Scratch, "detached-pen.status");
            var pty = new Pty { TimeoutSeconds = 90, HangupOn = "AGENT-UP", InAShell = true, StatusFile = statusFile };
            var terminal = Task.Run(() => pty.Run(Cli, "run", "bash", "-c",
                "until [ -e /run/pen/attach/detach.pid ]; do sleep 0.1; done; trap 'exit 5' HUP; echo AGENT''-UP; "
                    + "while :; do sleep 0.1; done"));
            string? container = null;
            var started = Polling.WaitUntil(
                () => (container = BackgroundSession.FindAgentContainer(Key)) is not null, WaitTimeout);
            if (!started || container is null)
                throw new InvalidOperationException("the detached terminal's session didn't start");
            var sessionDir = GetSessionDir(container);
            using (Locks.Hold(Path.Combine(sessionDir, "attach.lock"), exclusive: false))
            {
                using var attached = BackgroundSession.StartEntrypoint(container, "--attach", "detach", "--", "sh",
                    "-c", "until [ -e /tmp/detach ]; do sleep 0.1; done");
                DetachedAgentStopped =
                    Polling.WaitUntil(() => ExistsIn(container, "/run/pen/state/ending"), WaitTimeout);
                Thread.Sleep(SettleTime);
                UpAfterDetachedClose = !attached.HasExited && Docker.ListRunningNames().Contains(container)
                    && !File.Exists(statusFile);

                // Not required to succeed: a session that ended at the hangup is reported by the checks.
                Docker.Run("exec", "-u", "0", container, "touch", "/tmp/detach");
                DetachedAttach = attached.WaitForExit();
            }
            DetachedPenStatus = Polling.WaitUntil(() => File.Exists(statusFile), WaitTimeout)
                ? File.ReadAllText(statusFile).Trim()
                : null;
            DetachedTerminal = terminal.GetAwaiter().GetResult();
            ContainersAfterDetach = Docker.CountContainers(Key);
            DetachedSessionClosed = !File.Exists(Path.Combine(sessionDir, "compose.yaml"));
        }

        /// <summary>On a terminal, runs pen from a shell with nothing attached, and closes the terminal.</summary>
        private void CloseAShellsTerminalWithNothingAttached()
        {
            var statusFile = Path.Combine(Scratch, "plain-pen.status");
            PlainClosed = new Pty { TimeoutSeconds = 90, HangupOn = "READY", InAShell = true, StatusFile = statusFile }
                .Run(Cli, "run", "bash", "-c", "echo READY; sleep 60");
            // The shell exits at the hangup, so this is measured from about then.
            PlainClosedPenExited = Polling.WaitUntil(() => File.Exists(statusFile), TimeSpan.FromSeconds(10));
            ContainersAfterPlainClose = Docker.CountContainers(Key);
        }

        /// <summary>On a terminal, runs an interactive bash login shell as the agent, attaches a process, closes the
        /// terminal and then, once the shell has exited, sends SIGHUP to pen.</summary>
        private void CloseATerminalWhileAttached()
        {
            var pidFile = Path.Combine(Scratch, "closed-pen.pid");
            var pty = new Pty { TimeoutSeconds = 90, PidFile = pidFile, HangupOn = "SHELL-UP", InAShell = true }
                .SendOn("ATTACHED", "echo SHELL''-UP\\r");
            var terminal = Task.Run(() => pty.Run(Cli, "run", "bash", "-c",
                "until [ -e /run/pen/attach/closed.pid ]; do sleep 0.1; done; echo ATTACHED; exec bash -il"));
            string? container = null;
            var started = Polling.WaitUntil(
                () => (container = BackgroundSession.FindAgentContainer(Key)) is not null, WaitTimeout);
            if (!started || container is null)
                throw new InvalidOperationException("the closed terminal's session didn't start");
            using var gate = Locks.Hold(Path.Combine(GetSessionDir(container), "attach.lock"), exclusive: false);
            using var attached =
                BackgroundSession.StartEntrypoint(container, "--attach", "closed", "--", "sleep", "600");
            var shell = Polling.WaitUntil(() => File.Exists(pidFile), WaitTimeout)
                ? File.ReadAllText(pidFile).Trim()
                : throw new InvalidOperationException("pty-run.py wrote no PID");
            var pen = new HostCommand("pgrep", ["-P", shell]).Run().RequireSuccess().CapturedStdout;

            ClosedShellStopped = Polling.WaitUntil(() => ExistsIn(container, "/run/pen/state/ending"), WaitTimeout);
            Thread.Sleep(SettleTime);
            UpAfterClose = !attached.HasExited && Docker.ListRunningNames().Contains(container) && IsRunning(pen);

            if (IsRunning(pen))
                SignalPen("HUP", pen);
            ClosedPenExited = Polling.WaitUntil(() => !IsRunning(pen), WaitTimeout);
            Closed = terminal.GetAwaiter().GetResult();
            ClosedsAttach = attached.WaitForExit();
            ContainersAfterClose = Docker.CountContainers(Key);
        }

        /// <summary>Without a terminal, attaches a process, then sends SIGHUP to pen twice.</summary>
        private void HangUpTwiceWhileAttached()
        {
            using var session = BackgroundSession.Start(Cli, Key, "run", "sh", "-c", """
                trap 'echo AGENT-HUP; exit 4' HUP
                echo READY
                while :; do sleep 0.1; done
                """);
            if (!session.WaitForOutput("READY", WaitTimeout))
                throw new InvalidOperationException($"the agent didn't start: {session.Pen.OutputSoFar}");
            var sessionDir = GetSessionDir(session.Container);
            using var gate = Locks.Hold(Path.Combine(sessionDir, "attach.lock"), exclusive: false);
            using var attached = session.StartEntrypoint("--attach", "held", "--", "sleep", "600");
            WaitUntilIn(session.Container, "/run/pen/attach/held.pid");

            session.Pen.Signal("HUP");
            AgentStoppedByHangup = session.WaitForOutput(WaitMessage, WaitTimeout);
            // A stop that went on to remove the container would have done so at once.
            Thread.Sleep(SettleTime);
            UpAfterHangup = !attached.HasExited && session.IsContainerRunning() && !session.Pen.HasExited;

            session.Pen.Signal("HUP");
            Owner = session.WaitForExit();
            OwnersAttach = attached.WaitForExit();
            ContainersAfterSecondHangup = Docker.CountContainers(Key);
            OwnersSessionClosed = !File.Exists(Path.Combine(sessionDir, "compose.yaml"));
        }

        /// <summary>Without a terminal, attaches a process to a --docker session and pauses it as pen worktree add
        /// does, holding worktree-admin.lock exclusive while the container is paused; sends SIGHUP to pen, then
        /// unpauses the session and, once the agent has exited, sends SIGHUP again. The window of a real pen worktree
        /// add's pause is too short to aim a signal at.</summary>
        private void HangUpWhilePausedAndAttached()
        {
            using var session = BackgroundSession.Start(Cli, Key, "--docker", "run", "sh", "-c", """
                trap 'echo AGENT-HUP; exit 4' HUP
                echo READY
                while :; do sleep 0.1; done
                """);
            if (!session.WaitForOutput("READY", WaitTimeout))
                throw new InvalidOperationException($"the agent didn't start: {session.Pen.OutputSoFar}");
            var sessionDir = GetSessionDir(session.Container);
            using var gate = Locks.Hold(Path.Combine(sessionDir, "attach.lock"), exclusive: false);
            using var attached = session.StartEntrypoint("--attach", "paused", "--", "sleep", "600");
            WaitUntilIn(session.Container, "/run/pen/attach/paused.pid");

            using (Locks.Hold(Path.Combine(RuntimeDir, "worktree-admin.lock"), exclusive: true))
            {
                Docker.Run("pause", session.Container).RequireSuccess();
                try
                {
                    session.Pen.Signal("HUP");
                    PausedStopWaited = session.WaitForOutput(
                        "waiting for pen worktree add or remove to finish in this repo", WaitTimeout);
                    // A stop that went on to remove the container would have done so at once.
                    Thread.Sleep(SettleTime);
                    // docker ps lists a paused container too.
                    UpWhilePaused = !attached.HasExited && session.IsContainerRunning() && !session.Pen.HasExited;
                }
                finally
                {
                    Docker.Run("unpause", session.Container);
                }
            }
            PausedAgentStopped = session.WaitForOutput(WaitMessage, WaitTimeout);
            Thread.Sleep(SettleTime);
            UpAfterUnpause = !attached.HasExited && session.IsContainerRunning() && !session.Pen.HasExited;

            session.Pen.Signal("HUP");
            Paused = session.WaitForExit();
            PausedsAttach = attached.WaitForExit();
            ContainersAfterPaused = Docker.CountContainers(Key);
        }

        /// <summary>On a terminal, runs an interactive bash login shell as the agent, attaches a process, then sends
        /// SIGTERM to pen and, once the shell has exited, SIGHUP.</summary>
        private void StopAShellOnATerminalWhileAttached()
        {
            var pidFile = Path.Combine(Scratch, "terminal-pen.pid");
            var pty = new Pty { TimeoutSeconds = 90, PidFile = pidFile }
                .SendOn("ATTACHED", "touch /tmp/shell-up\\r");
            var terminal = Task.Run(() => pty.Run(Cli, "run", "bash", "-c",
                "until [ -e /run/pen/attach/tty.pid ]; do sleep 0.1; done; echo ATTACHED; exec bash -il"));
            string? container = null;
            var started = Polling.WaitUntil(
                () => (container = BackgroundSession.FindAgentContainer(Key)) is not null, WaitTimeout);
            if (!started || container is null)
                throw new InvalidOperationException("the terminal's session didn't start");
            using var gate = Locks.Hold(Path.Combine(GetSessionDir(container), "attach.lock"), exclusive: false);
            using var attached = BackgroundSession.StartEntrypoint(container, "--attach", "tty", "--", "sleep", "600");
            // The shell ran the typed command, so it's interactive and ignores SIGTERM by now.
            WaitUntilIn(container, "/tmp/shell-up");
            var pen = File.ReadAllText(pidFile).Trim();

            SignalPen("TERM", pen);
            ShellStopped = Polling.WaitUntil(() => ExistsIn(container, "/run/pen/state/ending"), WaitTimeout);
            Thread.Sleep(SettleTime);
            UpAfterShellStopped = !attached.HasExited && Docker.ListRunningNames().Contains(container)
                && !terminal.IsCompleted;

            SignalPen("HUP", pen);
            Terminal = terminal.GetAwaiter().GetResult();
            TerminalsAttach = attached.WaitForExit();
            ContainersAfterTerminal = Docker.CountContainers(Key);
        }

        /// <summary>Gets the session dir of the session whose agent container is <paramref name="container"/>
        /// (key-ID-agent).</summary>
        private string GetSessionDir(string container) =>
            Path.Combine(RuntimeDir, "sessions", container[(Key.Length + 1)..^"-agent".Length]);

        private static bool ExistsIn(string container, string path) =>
            Docker.Run("exec", "-u", "0", container, "test", "-e", path).ExitCode == 0;

        private static void WaitUntilIn(string container, string path)
        {
            if (!Polling.WaitUntil(() => ExistsIn(container, path), WaitTimeout))
                throw new InvalidOperationException($"{path} didn't appear in {container}");
        }

        /// <summary>Checks whether the process <paramref name="pid"/> is still running, as kill -0 does.</summary>
        private static bool IsRunning(string pid) => new HostCommand("kill", ["-0", pid]).Run().ExitCode == 0;

        /// <summary>Sends a signal to pen alone, as kill -s does.</summary>
        private static void SignalPen(string signal, string pid) =>
            new HostCommand("kill", ["-s", signal, pid]).Run().RequireSuccess();

        /// <summary>Runs an agent that reports each signal it gets, sends INT, QUIT, TERM, HUP, ALRM and RTMIN+3
        /// to its container in turn, then lets it exit.</summary>
        /// <param name="wrapper">The agent's wrapper, setsid to put it in a session of its own; or empty.</param>
        /// <returns>The session.</returns>
        private CommandResult RunWithForwardedSignals(string wrapper)
        {
            // The sleep runs in the background, where sh ignores INT and QUIT, so a signal ends only the wait. dash
            // knows real-time signals only by number: 37 is RTMIN+3 under glibc.
            string[] agent =
            [
                "sh", "-c", """
                    for signal in INT QUIT TERM HUP ALRM; do trap "echo GOT-$signal" "$signal"; done
                    trap "echo GOT-RTMIN+3" 37
                    echo READY
                    until [ -e /tmp/release-agent ]; do sleep 0.1 & wait $!; done
                    exit 2
                    """,
            ];
            string[] wrapped = wrapper.Length > 0 ? [wrapper, .. agent] : agent;
            using var session = BackgroundSession.Start(Cli, Key, ["run", .. wrapped]);
            if (!session.WaitForOutput("READY", TimeSpan.FromSeconds(30)))
                throw new InvalidOperationException($"the agent didn't start: {session.Pen.OutputSoFar}");
            foreach (var signal in new[] { "INT", "QUIT", "TERM", "HUP", "ALRM", "RTMIN+3" })
            {
                Docker.Run("kill", "-s", signal, session.Container).RequireSuccess();
                session.WaitForOutput($"GOT-{signal}", TimeSpan.FromSeconds(10));
            }
            session.RunAsAgent("touch", "/tmp/release-agent");
            return session.WaitForExit();
        }
    }
}
