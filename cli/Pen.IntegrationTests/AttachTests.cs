namespace Pen.IntegrationTests;

/// <summary>pen attach into running sessions: readiness, what an attached command shares with the agent, the env it
/// gets, the end wait, the owner's hangups and death, signals and exit codes, Ctrl-P, and a pause while it
/// starts.</summary>
public sealed class AttachTests(AttachTests.Fixture fixture) : IClassFixture<AttachTests.Fixture>
{
    private const string WaitMessage =
        "1 attached shell is still running; waiting for it to exit (Ctrl-C ends the session now)";

    [Fact(DisplayName = "a pen attach started before the agent phase is ready waits for it")]
    public void AnAttachWaitsForReady() =>
        Assert.True(fixture.EarlyRanBeforeReady == "", $"before ready: {fixture.EarlyRanBeforeReady}");

    [Fact(DisplayName = "...then runs")]
    public void AnAttachRunsOnceReady() =>
        Assert.True(fixture.Early.ExitCode == 0 && fixture.Early.HasStdoutLine("EARLY-RAN"), fixture.Early.Describe());

    [Fact(DisplayName = "an attached command runs as the agent's user, in the subdirectory pen attach started in")]
    public void TheCommandRunsAsTheAgentInTheStartDir() =>
        Assert.True(
            fixture.Shared.HasStdoutLine($"uid={IntegrationEnvironment.AgentUid}")
                && fixture.Shared.HasStdoutLine($"pwd={fixture.SubDir}"),
            fixture.Shared.Describe());

    [Fact(DisplayName = "...sees a file the agent wrote to /tmp")]
    public void TheCommandSeesTheAgentsTmp() => AssertShared("from-agent=agent-was-here");

    [Fact(DisplayName = "...has the proxy env")]
    public void TheCommandHasTheProxyEnv() => AssertShared("https_proxy=http://proxy:3128");

    [Fact(DisplayName = "...is refused a domain that isn't allowed (example.com → 403 from the proxy)")]
    public void TheCommandIsRefusedABlockedDomain() => AssertShared("blocked=403");

    [Fact(DisplayName = "...and reaches an allowed one (github.com → 200 through the proxy)")]
    public void TheCommandReachesAnAllowedDomain()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        AssertShared("allowed=200");
    }

    [Fact(DisplayName = "...gets the session's GitHub token from the container, though the user config has changed")]
    public void TheCommandGetsTheSessionsToken() => AssertShared("token=[ghp_attach_fake_session_token]");

    [Fact(DisplayName = "...gets [env] the session started with from the container, though the user config has "
        + "dropped it")]
    public void TheCommandGetsTheSessionsEnv() => AssertShared("at-start=[from the start]");

    [Fact(DisplayName = "...and the user config's [env] as it is now")]
    public void TheCommandGetsTheCurrentEnv()
    {
        AssertShared("changed=[new value]");
        AssertShared("added=[added since]");
    }

    [Fact(DisplayName = "...and the host's COLORTERM")]
    public void TheCommandGetsColorterm() => AssertShared("colorterm=[truecolor]");

    [Fact(DisplayName = "--session picks the session from a directory outside the project")]
    public void SessionWorksFromElsewhere() =>
        Assert.True(
            fixture.FromElsewhere.ExitCode == 0 && fixture.FromElsewhere.HasStdoutLine($"pwd={fixture.ProjectDir}"),
            fixture.FromElsewhere.Describe());

    [Fact(DisplayName = "an attached command's exit code is pen attach's")]
    public void TheExitCodePassesThrough() => Assert.True(fixture.Exit5.ExitCode == 5, fixture.Exit5.Describe());

    [Theory(DisplayName = "without a terminal, a signal to pen attach reaches the command once")]
    [InlineData("INT", 11)]
    [InlineData("TERM", 12)]
    public void ASignalReachesTheCommand(string signal, int exitCode)
    {
        var result = fixture.Signalled[signal];
        Assert.True(
            result.ExitCode == exitCode && result.StdoutLines.Count(line => line == $"GOT-{signal}") == 1,
            result.Describe());
    }

    [Fact(DisplayName = "without a terminal, a SIGINT to pen attach's whole process group, as Ctrl-C gives a shell's "
        + "job, reaches the command once, and pen attach exits 130 rather than docker exec's 0")]
    public void AGroupInterruptIsntTakenForSuccess() => AssertGroupSignalled("INT", 130);

    [Fact(DisplayName = "without a terminal, a SIGQUIT to pen attach's whole process group, as Ctrl-\\ gives a shell's "
        + "job, reaches the command once, and pen attach exits 131 rather than docker exec's 2")]
    public void AGroupQuitIsntTakenForTheCommands() => AssertGroupSignalled("QUIT", 131);

    [Fact(DisplayName = "without a terminal, a SIGHUP to pen attach's whole process group reaches the command once, "
        + "and pen attach exits 129 with a warning that the command may still be running")]
    public void AGroupHangupIsReported() => AssertGroupSignalled("HUP", 129);

    [Fact(DisplayName = "a SIGTERM to pen attach alone that the command ignores ends pen attach after its grace with "
        + "143 and a warning that the command may still be running")]
    public void AnIgnoredTermEndsPenAttach() =>
        Assert.True(
            fixture.IgnoredTerm.ExitCode == 143
                && fixture.IgnoredTerm.Stderr.Contains(
                    "pen attach got SIGTERM, which was passed on; the command may still be running in session",
                    StringComparison.Ordinal),
            fixture.IgnoredTerm.Describe());

    [Fact(DisplayName = "on a terminal, a SIGTERM to pen attach alone that the command ignores ends pen attach after "
        + "its grace with 143 and the warning, and leaves the terminal as it was")]
    public void AnIgnoredTermOnATerminalRestoresIt() =>
        Assert.True(
            fixture.TerminalTermed.ExitCode == 143
                && fixture.TerminalTermed.Text.Contains(
                    "pen attach got SIGTERM, which was passed on; the command may still be running in session",
                    StringComparison.Ordinal)
                && fixture.TerminalTermed.Text.Contains("TERMINAL-RESTORED", StringComparison.Ordinal),
            fixture.TerminalTermed.Describe());

    [Fact(DisplayName = "a SIGINT that ends docker exec before the attach has registered its command still reaches the "
        + "command once it registers, more than 5 s later, and pen attach says it waits for that, then exits 130")]
    public void ASignalBeforeRegistrationReachesTheCommand() =>
        Assert.True(
            fixture.LateRegistered.ExitCode == 130
                && fixture.LateRegistered.Stderr.Contains(
                    "pen: passing SIGINT on once the command starts (up to 105 s)\n", StringComparison.Ordinal)
                && fixture.LateRegistered.Stderr.Contains(
                    "pen attach got SIGINT, which was passed on; the command may still be running in session",
                    StringComparison.Ordinal)
                && fixture.LateRegisteredWaited
                && !fixture.LateCommandRunning,
            $"waited: {fixture.LateRegisteredWaited}; still running: {fixture.LateCommandRunning}; "
                + fixture.LateRegistered.Describe());

    [Fact(DisplayName = "on a terminal, Ctrl-P reaches the command at once")]
    public void CtrlPIsPassedThrough() =>
        Assert.True(fixture.Terminal.Text.Contains("KEY=10", StringComparison.Ordinal), fixture.Terminal.Describe());

    [Fact(DisplayName = "...and Ctrl-C reaches it, with its exit code pen attach's")]
    public void CtrlCReachesTheCommand() =>
        Assert.True(
            fixture.Terminal.Text.Contains("GOT-INT", StringComparison.Ordinal) && fixture.Terminal.ExitCode == 9,
            fixture.Terminal.Describe());

    [Fact(DisplayName = "on a terminal, a SIGINT to pen attach's process group from outside the terminal reaches the "
        + "command once, and pen attach exits 130 rather than docker exec's 0")]
    public void AnOutsideInterruptOnATerminalIsntTakenForSuccess() =>
        Assert.True(
            fixture.TerminalInterrupted.ExitCode == 130
                && fixture.TerminalInterrupted.Text.Contains(
                    "pen attach got SIGINT, which was passed on; the command may still be running in session",
                    StringComparison.Ordinal)
                && fixture.TerminalInterrupts == "1",
            $"interrupts: {fixture.TerminalInterrupts}; {fixture.TerminalInterrupted.Describe()}");

    [Fact(DisplayName = "closing pen attach's terminal passes the hangup on to the command, and pen attach ends "
        + "within 10 s")]
    public void ClosingTheTerminalHangsUpTheCommand() =>
        Assert.True(
            fixture.CommandGotTheHangup && fixture.ClosedTerminal is { TimedOut: false, AfterHangupSeconds: < 10 },
            fixture.ClosedTerminal.Describe());

    [Fact(DisplayName = "a pen attach to a session without Docker-in-Docker doesn't wait for pen worktree add, which " +
        "doesn't pause it")]
    public void AnAttachDoesntWaitForWorktreeAdmin() =>
        Assert.True(
            fixture.LockHeld.ExitCode == 0 && fixture.LockHeld.HasStdoutLine("LOCK-RAN")
                && !fixture.LockHeld.Stderr.Contains("waiting for pen worktree", StringComparison.Ordinal),
            fixture.LockHeld.Describe());

    [Fact(DisplayName = "a pen attach started while pen worktree add has the repo's --docker sessions paused waits, " +
        "then runs")]
    public void AnAttachWaitsForAPause() =>
        Assert.True(
            fixture.WaitedWhilePaused && fixture.Paused.ExitCode == 0 && fixture.Paused.HasStdoutLine("PAUSE-RAN")
                && fixture.Paused.Stderr.Contains(
                    "waiting for pen worktree add or remove to finish in this repo", StringComparison.Ordinal),
            fixture.Paused.Describe());

    [Fact(DisplayName = "a docker exec Docker refused because the session was paused just then is started again once "
        + "it's unpaused")]
    public void ARefusedExecIsRetried() =>
        Assert.True(
            fixture.Retried.ExitCode == 0 && fixture.Retried.HasStdoutLine("RETRY-RAN")
                && fixture.Retried.Stderr.Contains("was paused as the command started", StringComparison.Ordinal),
            fixture.Retried.Describe());

    [Fact(DisplayName = "...unless a SIGINT came while it waited for the unpause: then pen attach stops before the "
        + "command starts")]
    public void ASignalDuringTheRetryWaitStopsIt() =>
        Assert.True(
            fixture.InterruptedRetry.ExitCode == 1
                && fixture.InterruptedRetry.Stderr.Contains(
                    "stopped before the command started", StringComparison.Ordinal)
                && !fixture.InterruptedRetryRan,
            $"ran: {fixture.InterruptedRetryRan}; {fixture.InterruptedRetry.Describe()}");

    [Fact(DisplayName = "...but a command that ran and failed just before a pause is never run again")]
    public void ACommandThatRanIsntRetried() =>
        Assert.True(
            fixture.NotRetried.ExitCode == 1 && fixture.RunsOfNotRetried == "1"
                && !fixture.NotRetried.Stderr.Contains("was paused", StringComparison.Ordinal),
            $"runs: {fixture.RunsOfNotRetried}; {fixture.NotRetried.Describe()}");

    [Fact(DisplayName = "...nor one whose creation the daemon's events may have dropped, after 300 more before the "
        + "pause")]
    public void ACommandWhoseCreationMayBeLostIsntRetried() =>
        Assert.True(
            fixture.Flooded.ExitCode == 1 && fixture.RunsOfFlooded == "1"
                && !fixture.Flooded.Stderr.Contains("was paused", StringComparison.Ordinal),
            $"runs: {fixture.RunsOfFlooded}; {fixture.Flooded.Describe()}");

    [Fact(DisplayName = "the agent exits while pen attach runs: the container stays up and the session's pen shows "
        + "the wait message")]
    public void TheSessionWaitsForTheAttach() =>
        Assert.True(
            fixture.UpDuringWait && fixture.EndWaitOwner.Stderr.Contains(WaitMessage, StringComparison.Ordinal),
            fixture.EndWaitOwner.Describe());

    [Fact(DisplayName = "...a new pen attach is refused")]
    public void ANewAttachIsRefusedDuringTheWait() =>
        Assert.True(
            fixture.LateAttach.IsRefusal("the session is ending")
                && !fixture.LateAttach.Output.Contains("LATE-RAN", StringComparison.Ordinal),
            fixture.LateAttach.Describe());

    [Fact(DisplayName = "...and the session ends with the agent's exit code once pen attach exits, ended by its own "
        + "pen")]
    public void TheSessionEndsAfterTheAttach() =>
        Assert.True(
            fixture.EndWaitOwner.ExitCode == 3 && fixture.Holder.ExitCode == 0
                && !fixture.Holder.Output.Contains("ending session", StringComparison.Ordinal)
                && fixture.ContainersAfterEndWait == 0,
            $"containers left: {fixture.ContainersAfterEndWait}; {fixture.Holder.Describe()}; "
                + fixture.EndWaitOwner.Describe());

    [Fact(DisplayName = "a hangup to the session's pen with pen attach running stops only the agent")]
    public void AHangupStopsOnlyTheAgent() =>
        Assert.True(
            fixture.AgentStoppedByHangup && fixture.UpAfterHangup
                && fixture.HungUpOwner.StdoutLines.Count(line => line == "AGENT-HUP") == 1,
            fixture.HungUpOwner.Describe());

    [Fact(DisplayName = "...and a second ends everything: pen attach says the session ended and exits 137")]
    public void ASecondHangupEndsEverything() =>
        Assert.True(
            fixture.HungUpAttach.ExitCode == 137
                && fixture.HungUpAttach.Stderr.Contains(
                    $"pen: error: session {fixture.HungUpId} ended", StringComparison.Ordinal)
                && fixture.ContainersAfterHangups == 0,
            $"containers left: {fixture.ContainersAfterHangups}; {fixture.HungUpAttach.Describe()}");

    [Fact(DisplayName = "with the session's pen SIGKILLed, pen attach is refused, saying its pen has exited")]
    public void AnAttachToAnOwnerlessSessionIsRefused() =>
        Assert.True(fixture.OwnerlessAttach.IsRefusal("its pen has exited"), fixture.OwnerlessAttach.Describe());

    [Fact(DisplayName = "...pen true skips the session, saying a shell is attached, and, as the session has no " +
        "Docker-in-Docker, whose Git it would have to check, starts its own")]
    public void PenTrueSkipsTheSession() =>
        Assert.True(
            fixture.SkippedByPenTrue.ExitCode == 0
                && fixture.SkippedByPenTrue.Output.Contains(
                    "has 1 attached shell, so it wasn't ended", StringComparison.Ordinal)
                && fixture.SessionOpenAfterPenTrue,
            fixture.SkippedByPenTrue.Describe());

    [Fact(DisplayName = "...and the last pen attach ends the session when it exits")]
    public void TheLastAttachEndsTheSession() =>
        Assert.True(
            fixture.LastAttach.ExitCode == 0
                && fixture.LastAttach.Stderr.Contains(
                    $"ending session {fixture.KilledId}, whose pen exited without ending it", StringComparison.Ordinal)
                && !fixture.SessionOpenAfterLastAttach && fixture.ContainersAfterLastAttach == 0,
            $"open: {fixture.SessionOpenAfterLastAttach}; containers left: {fixture.ContainersAfterLastAttach}; "
                + fixture.LastAttach.Describe());

    [Fact(DisplayName = "in a --docker session, docker ps in pen attach shows a container the agent started")]
    public void AnAttachSeesTheSessionsDocker()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        Assert.True(fixture.DockerPs.HasStdoutLine("pen-attach-inner"), fixture.DockerPs.Describe());
    }

    /// <summary>
    /// Checks that a <paramref name="signal"/> to pen attach's whole process group reached the command once, and
    /// that pen attach exited <paramref name="exitCode"/> with the warning.
    /// </summary>
    private void AssertGroupSignalled(string signal, int exitCode)
    {
        var result = fixture.GroupSignalled[signal];
        var count = fixture.GroupSignalCounts[signal];
        Assert.True(
            result.ExitCode == exitCode
                && result.Stderr.Contains(
                    $"pen attach got SIG{signal}, which was passed on; the command may still be running in session",
                    StringComparison.Ordinal)
                && count == "1",
            $"signals the command got: {count}; {result.Describe()}");
    }

    private void AssertShared(string line) =>
        Assert.True(fixture.Shared.HasStdoutLine(line), $"no line \"{line}\"; {fixture.Shared.Describe()}");

    /// <summary>Runs sessions and pen attaches into them, recording what each step left.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        private const string Owner = "pen-attach-owner";

        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(60);

        /// <summary>How long a step that shouldn't end something is given to show that it doesn't.</summary>
        private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(3);

        internal string ProjectDir => Project.Dir;

        internal string SubDir => Path.Combine(Project.Dir, "src", "deep");

        internal string EarlyRanBeforeReady { get; private set; } = null!;

        internal CommandResult Early { get; private set; } = null!;

        internal CommandResult Shared { get; private set; } = null!;

        internal CommandResult FromElsewhere { get; private set; } = null!;

        internal CommandResult Exit5 { get; private set; } = null!;

        internal Dictionary<string, CommandResult> Signalled { get; } = [];

        /// <summary>Gets pen attach's result after each signal to its whole process group, by its name.</summary>
        internal Dictionary<string, CommandResult> GroupSignalled { get; } = [];

        /// <summary>Gets how many times the command got each signal sent to pen attach's process group.</summary>
        internal Dictionary<string, string> GroupSignalCounts { get; } = [];

        internal CommandResult IgnoredTerm { get; private set; } = null!;

        internal PtyResult TerminalTermed { get; private set; } = null!;

        internal CommandResult LateRegistered { get; private set; } = null!;

        internal bool LateRegisteredWaited { get; private set; }

        internal bool LateCommandRunning { get; private set; }

        internal CommandResult InterruptedRetry { get; private set; } = null!;

        internal bool InterruptedRetryRan { get; private set; }

        internal PtyResult Terminal { get; private set; } = null!;

        internal PtyResult TerminalInterrupted { get; private set; } = null!;

        internal string TerminalInterrupts { get; private set; } = null!;

        internal PtyResult ClosedTerminal { get; private set; } = null!;

        internal bool CommandGotTheHangup { get; private set; }

        internal bool WaitedWhilePaused { get; private set; }

        internal CommandResult Paused { get; private set; } = null!;

        /// <summary>Gets the pen attach to the main session run while worktree-admin.lock was held exclusive.</summary>
        internal CommandResult LockHeld { get; private set; } = null!;

        internal CommandResult Retried { get; private set; } = null!;

        internal CommandResult NotRetried { get; private set; } = null!;

        internal string RunsOfNotRetried { get; private set; } = null!;

        internal CommandResult Flooded { get; private set; } = null!;

        internal string RunsOfFlooded { get; private set; } = null!;

        internal bool UpDuringWait { get; private set; }

        internal CommandResult LateAttach { get; private set; } = null!;

        internal CommandResult Holder { get; private set; } = null!;

        internal CommandResult EndWaitOwner { get; private set; } = null!;

        internal int ContainersAfterEndWait { get; private set; }

        internal string HungUpId { get; private set; } = null!;

        internal bool AgentStoppedByHangup { get; private set; }

        internal bool UpAfterHangup { get; private set; }

        internal CommandResult HungUpOwner { get; private set; } = null!;

        internal CommandResult HungUpAttach { get; private set; } = null!;

        internal int ContainersAfterHangups { get; private set; }

        internal string KilledId { get; private set; } = null!;

        internal CommandResult OwnerlessAttach { get; private set; } = null!;

        internal CommandResult SkippedByPenTrue { get; private set; } = null!;

        internal bool SessionOpenAfterPenTrue { get; private set; }

        internal CommandResult LastAttach { get; private set; } = null!;

        internal bool SessionOpenAfterLastAttach { get; private set; }

        internal int ContainersAfterLastAttach { get; private set; }

        internal CommandResult DockerPs { get; private set; } = null!;

        protected override void Prepare()
        {
            Directory.CreateDirectory(SubDir);
            RunMain();
            RunHangups();
            RunKilledOwner();
            RunDocker();
        }

        /// <summary>One session, attached to in turn: before it's ready, to read what it shares, for exit codes,
        /// signals, a terminal and pauses; then its agent exits while one is attached.</summary>
        private void RunMain()
        {
            Project.RunGit("remote", "add", "origin", $"git@github.com:{Owner}/repo.git");
            Home.WriteConfig(
                "[env]", "AT_START = \"from the start\"", "CHANGED = \"old value\"",
                "[github]", $"{Owner} = \"ghp_attach_fake_session_token\"");
            using var session = BackgroundSession.Start(Cli, Key, "run", "bash", "-c", """
                echo agent-was-here >/tmp/from-agent
                until [ -e /tmp/release-agent ]; do sleep 0.1; done
                exit 3
                """);
            var id = ReadId(session);

            // The agent can remove ready, as it could keep the agent phase from writing it.
            session.RunAsAgent("sh", "-c", "until [ -e /run/pen/state/ready ]; do sleep 0.1; done");
            session.RunAsAgent("rm", "/run/pen/state/ready");
            using (var early = Cli.Start("attach", "echo", "EARLY-RAN"))
            {
                Thread.Sleep(TimeSpan.FromSeconds(3));
                EarlyRanBeforeReady = early.HasExited ? $"exited: {early.OutputSoFar}" : early.OutputSoFar;
                session.RunAsAgent("touch", "/run/pen/state/ready");
                Early = early.WaitForExit();
            }

            Home.WriteConfig("[env]", "CHANGED = \"new value\"", "ADDED = \"added since\"");
            Shared = Cli.WithWorkingDirectory(SubDir).WithEnvironment("COLORTERM", "truecolor").Run(
                "attach", "sh", "-c", """
                echo "uid=$(id -u)"
                echo "pwd=$(pwd)"
                echo "from-agent=$(cat /tmp/from-agent)"
                echo "https_proxy=$HTTPS_PROXY"
                echo "blocked=$(curl -s -o /dev/null -w '%{http_connect}' -I https://example.com)"
                echo "allowed=$(curl -s -m 10 -o /dev/null -w '%{http_code}' -I https://github.com)"
                echo "token=[$GH_TOKEN]"
                echo "at-start=[$AT_START]"
                echo "changed=[$CHANGED]"
                echo "added=[$ADDED]"
                echo "colorterm=[$COLORTERM]"
                """);
            Home.MakeToolFree();
            FromElsewhere = Cli.WithWorkingDirectory(Scratch).Run("attach", "--session", id, "sh", "-c",
                "echo \"pwd=$(pwd)\"");
            Exit5 = Cli.Run("attach", "sh", "-c", "exit 5");
            Signalled["INT"] = RunSignalled("INT");
            Signalled["TERM"] = RunSignalled("TERM");
            foreach (var signal in new[] { "INT", "QUIT", "HUP" })
                RunGroupSignalled(session, signal);
            RunIgnoredTerm(session);
            RunTerminalTermed(session);
            RunLateRegistration(session);
            Terminal = new Pty { TimeoutSeconds = 60 }
                .SendOn("READY", "\\x10")
                .SendOn("KEY=10", "\\x03")
                .Run(Cli, "attach", "bash", "-c", """
                    trap 'echo GOT-INT; exit 9' INT
                    echo READY
                    IFS= read -rsn1 key
                    printf 'KEY=%x\n' "'$key"
                    while :; do sleep 0.1; done
                    """);
            RunTerminalInterrupted(session);
            ClosedTerminal = new Pty { TimeoutSeconds = 60, HangupOn = "READY" }
                .Run(Cli, "attach", "bash", "-c", """
                    trap 'echo hup >/tmp/attach-got-hup; exit 0' HUP
                    echo READY
                    while :; do sleep 0.1; done
                    """);
            CommandGotTheHangup = Polling.WaitUntil(
                () => session.RunAsAgent("test", "-e", "/tmp/attach-got-hup").ExitCode == 0, WaitTimeout);
            RunLockHeld();
            RunRetries(session);

            using var holder = Cli.Start("attach", "sh", "-c", """
                echo HOLDING
                until [ -e /tmp/release-holder ]; do sleep 0.1; done
                """);
            WaitForOutput(holder, "HOLDING");
            session.RunAsAgent("touch", "/tmp/release-agent");
            session.WaitForOutput(WaitMessage, WaitTimeout);
            UpDuringWait = session.IsContainerRunning() && !session.Pen.HasExited;
            LateAttach = Cli.Run("attach", "echo", "LATE-RAN");
            session.RunAsAgent("touch", "/tmp/release-holder");
            Holder = holder.WaitForExit();
            EndWaitOwner = session.WaitForExit();
            ContainersAfterEndWait = Docker.CountContainers(Key);
            Project.RunGit("remote", "remove", "origin");
        }

        /// <summary>Runs a command through pen attach that traps <paramref name="signal"/>, and sends pen attach
        /// that signal alone once it runs.</summary>
        private CommandResult RunSignalled(string signal)
        {
            using var attach = Cli.Start("attach", "sh", "-c", """
                trap 'echo GOT-INT; exit 11' INT
                trap 'echo GOT-TERM; exit 12' TERM
                echo READY
                i=0; while [ $i -lt 600 ]; do sleep 0.1; i=$((i + 1)); done
                """);
            WaitForOutput(attach, "READY");
            attach.Signal(signal);
            return attach.WaitForExit();
        }

        /// <summary>Starts pen attach with these arguments in a process group of its own, as a shell runs a job,
        /// writing the group's ID to <paramref name="pgidFile"/>.</summary>
        private RunningCommand StartInOwnGroup(string pgidFile, params string[] args)
        {
            const string InOwnGroup =
                "import os, sys; os.setpgid(0, 0); open(sys.argv[1], 'w').write(str(os.getpid())); "
                + "os.execv(sys.argv[2], sys.argv[2:])";
            return Cli.Wrap("python3", ["-c", InOwnGroup, pgidFile, IntegrationEnvironment.PenPath, .. args]).Start();
        }

        /// <summary>Sends <paramref name="signal"/> to the process group whose ID <paramref name="pgidFile"/>
        /// holds, or with <paramref name="group"/> false to that process alone.</summary>
        private static void Kill(string signal, string pgidFile, bool group = true)
        {
            var id = File.ReadAllText(pgidFile).Trim();
            var kill = new HostCommand("kill", ["-s", signal, "--", group ? "-" + id : id]).Run();
            if (kill.ExitCode != 0)
                throw new InvalidOperationException($"kill failed: {kill.Output}");
        }

        /// <summary>Runs pen attach in a process group of its own with a command that notes each
        /// <paramref name="signal"/> it gets, and sends the whole group that signal once the command runs.</summary>
        private void RunGroupSignalled(BackgroundSession session, string signal)
        {
            var pgidFile = Path.Combine(Scratch, $"attach-pgid-{signal}");
            var note = $"/tmp/group-{signal}";
            // Bounded, so a signal that never reaches it fails only its test.
            using var attach = StartInOwnGroup(pgidFile, "attach", "sh", "-c", $$"""
                trap 'echo got >>{{note}}; exit 7' {{signal}}
                echo READY
                i=0; while [ $i -lt 600 ]; do sleep 0.1; i=$((i + 1)); done
                """);
            WaitForOutput(attach, "READY");
            Kill(signal, pgidFile);
            GroupSignalled[signal] = attach.WaitForExit();
            Polling.WaitUntil(() => session.RunAsAgent("test", "-e", note).ExitCode == 0, WaitTimeout);
            // Time for a second signal, which the command mustn't get.
            Thread.Sleep(SettleTime);
            GroupSignalCounts[signal] = session.RunAsAgent("sh", "-c", $"cat {note} 2>/dev/null | wc -l")
                .CapturedStdout.Trim();
        }

        /// <summary>Runs pen attach on a terminal with a command that ignores SIGTERM, as an interactive shell does,
        /// sends pen attach alone SIGTERM once it runs, and releases the command once pen attach has exited.</summary>
        private void RunTerminalTermed(BackgroundSession session)
        {
            var pidFile = Path.Combine(Scratch, "termed-terminal.pid");
            var pty = new Pty { TimeoutSeconds = 90, PidFile = pidFile, ChecksTerminal = true };
            var terminal = Task.Run(() => pty.Run(Cli, "attach", "bash", "-c", """
                trap '' TERM
                touch /tmp/tty-term-ready
                i=0; while [ $i -lt 600 ] && [ ! -e /tmp/release-tty-term ]; do sleep 0.1; i=$((i + 1)); done
                """));
            try
            {
                if (!Polling.WaitUntil(
                        () => session.RunAsAgent("test", "-e", "/tmp/tty-term-ready").ExitCode == 0, WaitTimeout))
                {
                    throw new InvalidOperationException("the terminal's command didn't start");
                }
                // The PID file names the sh that checks the terminal, whose child pen attach is.
                var pen = new HostCommand("pgrep", ["-P", File.ReadAllText(pidFile).Trim()]).Run();
                var penPidFile = Path.Combine(Scratch, "termed-attach.pid");
                File.WriteAllText(penPidFile, pen.CapturedStdout.Trim());
                Kill("TERM", penPidFile, group: false);
                TerminalTermed = terminal.GetAwaiter().GetResult();
            }
            finally
            {
                session.RunAsAgent("touch", "/tmp/release-tty-term");
            }
        }

        /// <summary>
        /// Removes the session's ready, so an attach waits to register its command, starts pen attach in a process
        /// group of its own, sends the group SIGINT, which ends docker exec at once, and writes ready back 7 s later.
        /// </summary>
        private void RunLateRegistration(BackgroundSession session)
        {
            var pgidFile = Path.Combine(Scratch, "late-pgid");
            session.RunAsAgent("rm", "/run/pen/state/ready");
            try
            {
                using var attach = StartInOwnGroup(pgidFile, "attach", "sh", "-c", """
                    echo $$ >/tmp/late-pid
                    i=0; while [ $i -lt 600 ] && [ ! -e /tmp/release-late ]; do sleep 0.1; i=$((i + 1)); done
                    """);
                if (!Polling.WaitUntil(() => File.Exists(pgidFile), WaitTimeout))
                    throw new InvalidOperationException("pen attach didn't start");
                // Time for docker exec to start the entrypoint, which waits for ready.
                Thread.Sleep(SettleTime);
                Kill("INT", pgidFile);
                Thread.Sleep(TimeSpan.FromSeconds(7));
                LateRegisteredWaited = !attach.HasExited;
                session.RunAsAgent("touch", "/run/pen/state/ready");
                LateRegistered = attach.WaitForExit();
                Thread.Sleep(SettleTime);
                LateCommandRunning = session.RunAsAgent("sh", "-c",
                    "test -e /tmp/late-pid && kill -0 \"$(cat /tmp/late-pid)\"").ExitCode == 0;
            }
            finally
            {
                session.RunAsAgent("touch", "/run/pen/state/ready");
                session.RunAsAgent("touch", "/tmp/release-late");
            }
        }

        /// <summary>Runs a command through pen attach that ignores SIGTERM, sends pen attach alone SIGTERM once it
        /// runs, and releases the command once pen attach has exited.</summary>
        private void RunIgnoredTerm(BackgroundSession session)
        {
            using var attach = Cli.Start("attach", "sh", "-c", """
                trap '' TERM
                echo READY
                until [ -e /tmp/release-ignorer ]; do sleep 0.1; done
                """);
            WaitForOutput(attach, "READY");
            attach.Signal("TERM");
            IgnoredTerm = attach.WaitForExit();
            session.RunAsAgent("touch", "/tmp/release-ignorer");
        }

        /// <summary>Runs pen attach on a terminal with a command that notes each SIGINT it gets, sends pen attach's
        /// process group SIGINT from outside the terminal once the command runs, and releases the command, if it's
        /// still running, once pen attach has exited.</summary>
        private void RunTerminalInterrupted(BackgroundSession session)
        {
            var pidFile = Path.Combine(Scratch, "terminal-attach.pid");
            var pty = new Pty { TimeoutSeconds = 60, PidFile = pidFile };
            var terminal = Task.Run(() => pty.Run(Cli, "attach", "bash", "-c", """
                trap 'echo got >>/tmp/tty-int; exit 7' INT
                touch /tmp/tty-ready
                until [ -e /tmp/release-tty ]; do sleep 0.1; done
                """));
            if (!Polling.WaitUntil(() => session.RunAsAgent("test", "-e", "/tmp/tty-ready").ExitCode == 0, WaitTimeout))
                throw new InvalidOperationException("the terminal's command didn't start");
            // pty-run.py's child leads its own session, so pen attach's PID is its process group's.
            var kill = new HostCommand("kill", ["-s", "INT", "--", "-" + File.ReadAllText(pidFile).Trim()]).Run();
            if (kill.ExitCode != 0)
                throw new InvalidOperationException($"kill failed: {kill.Output}");
            TerminalInterrupted = terminal.GetAwaiter().GetResult();
            Polling.WaitUntil(() => session.RunAsAgent("test", "-e", "/tmp/tty-int").ExitCode == 0, WaitTimeout);
            session.RunAsAgent("touch", "/tmp/release-tty");
            // Time for a second INT, which the command mustn't get.
            Thread.Sleep(SettleTime);
            TerminalInterrupts = session.RunAsAgent("sh", "-c", "cat /tmp/tty-int | wc -l").CapturedStdout.Trim();
        }

        /// <summary>Holds worktree-admin.lock exclusive, as pen worktree add does, while a pen attach to a session
        /// without Docker-in-Docker, which pen worktree add doesn't pause, runs.</summary>
        private void RunLockHeld()
        {
            using (Locks.Hold(Path.Combine(RuntimeDir, "worktree-admin.lock"), exclusive: true))
                LockHeld = Cli.Run("attach", "echo", "LOCK-RAN");
        }

        /// <summary>Holds worktree-admin.lock exclusive with a --docker session paused, as pen worktree add does, while
        /// a pen attach starts; then unpauses and releases it.</summary>
        private void RunPaused(string container)
        {
            RunningCommand attach;
            using (Locks.Hold(Path.Combine(RuntimeDir, "worktree-admin.lock"), exclusive: true))
            {
                Docker.Run("pause", container).RequireSuccess();
                attach = Cli.Start("attach", "echo", "PAUSE-RAN");
                try
                {
                    WaitedWhilePaused = Polling.WaitUntil(
                            () => attach.OutputSoFar.Contains("waiting for pen worktree add", StringComparison.Ordinal),
                            WaitTimeout)
                        && WaitsFor(attach, SettleTime);
                }
                finally
                {
                    Docker.Run("unpause", container).RequireSuccess();
                }
            }
            using (attach)
                Paused = attach.WaitForExit();
        }

        /// <summary>Runs pen attach with a docker that pauses the session around its exec: just before it, which
        /// Docker refuses, and just after it, once the command has run.</summary>
        private void RunRetries(BackgroundSession session)
        {
            var before = Path.Combine(Scratch, "shim-before");
            Retried = WritePausingShim(before, session.Container, pauseFirst: true)
                .Run("attach", "echo", "RETRY-RAN");
            var interrupted = Path.Combine(Scratch, "shim-interrupted");
            using (var attach = WritePausingShim(interrupted, session.Container, pauseFirst: true)
                .Start("attach", "sh", "-c", "echo ran >>/tmp/interrupted-retry"))
            {
                WaitForOutput(attach, "was paused as the command started");
                attach.Signal("INT");
                InterruptedRetry = attach.WaitForExit();
            }
            WaitForUnpause(session);
            InterruptedRetryRan = session.RunAsAgent("test", "-e", "/tmp/interrupted-retry").ExitCode == 0;
            var after = Path.Combine(Scratch, "shim-after");
            NotRetried = WritePausingShim(after, session.Container, pauseFirst: false)
                .Run("attach", "sh", "-c", "echo ran >>/tmp/not-retried; exit 1");
            WaitForUnpause(session);
            RunsOfNotRetried = session.RunAsAgent("sh", "-c", "wc -l </tmp/not-retried").CapturedStdout.Trim();

            var flooding = Path.Combine(Scratch, "shim-flood");
            Flooded = WritePausingShim(flooding, session.Container, pauseFirst: false, flood: true)
                .Run("attach", "sh", "-c", "echo ran >>/tmp/flooded; exit 1");
            WaitForUnpause(session);
            RunsOfFlooded = session.RunAsAgent("sh", "-c", "wc -l </tmp/flooded").CapturedStdout.Trim();
        }

        private static void WaitForUnpause(BackgroundSession session)
        {
            // docker ps lists a paused container as running.
            if (!Polling.WaitUntil(() => session.Inspect("{{.State.Paused}}") == "false", WaitTimeout))
                throw new InvalidOperationException("the session stayed paused");
        }

        /// <summary>Writes a docker into <paramref name="dir"/> that, on pen attach's first exec, pauses
        /// <paramref name="container"/> before it (<paramref name="pauseFirst"/>) or after it, and unpauses it 3 s
        /// later. With <paramref name="flood"/>, it first runs 100 execs in the container after it, 300 events, more
        /// than the 256 the daemon keeps.</summary>
        /// <returns>The pen with it first on PATH.</returns>
        private PenCli WritePausingShim(string dir, string container, bool pauseFirst, bool flood = false)
        {
            Directory.CreateDirectory(dir);
            var docker = ShellQuote.Quote(IntegrationEnvironment.DockerPath);
            var once = ShellQuote.Quote(Path.Combine(dir, "once"));
            var name = ShellQuote.Quote(container);
            var pause = $"{docker} pause {name} >/dev/null; ( sleep 3; {docker} unpause {name} ) >/dev/null 2>&1 &";
            var execs = flood
                ? $"i=0; while [ $i -lt 100 ]; do {docker} exec {name} true >/dev/null 2>&1 & i=$((i + 1)); done; "
                    + "wait\n    "
                : "";
            var body = pauseFirst
                ? $"{pause}\n    exec {docker} \"$@\""
                : $"{docker} \"$@\"; code=$?\n    {execs}{pause}\n    exit $code";
            var script = $$"""
                #!/bin/sh
                case " $* " in *" --attach "*)
                  if [ ! -e {{once}} ]; then
                    : >{{once}}
                    {{body}}
                  fi ;;
                esac
                exec {{docker}} "$@"

                """;
            var shim = Path.Combine(dir, "docker");
            File.WriteAllText(shim, script);
            File.SetUnixFileMode(shim, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return Cli.WithPathPrefix(dir);
        }

        /// <summary>Hangs up the session's pen twice while pen attach runs in it.</summary>
        private void RunHangups()
        {
            using var session = BackgroundSession.Start(Cli, Key, "run", "sh", "-c", """
                trap 'echo AGENT-HUP; exit 4' HUP
                while :; do sleep 0.1; done
                """);
            HungUpId = ReadId(session);
            using var attach = Cli.Start("attach", "sh", "-c", "echo HOLDING; while :; do sleep 0.1; done");
            WaitForOutput(attach, "HOLDING");

            session.Pen.Signal("HUP");
            AgentStoppedByHangup = session.WaitForOutput("AGENT-HUP", WaitTimeout);
            Thread.Sleep(SettleTime);
            UpAfterHangup = session.IsContainerRunning() && !session.Pen.HasExited && !attach.HasExited;

            session.Pen.Signal("HUP");
            HungUpAttach = attach.WaitForExit();
            HungUpOwner = session.WaitForExit();
            ContainersAfterHangups = Docker.CountContainers(Key);
        }

        /// <summary>SIGKILLs the session's pen while pen attach runs in it, runs pen true and another pen attach,
        /// then lets the first pen attach exit.</summary>
        private void RunKilledOwner()
        {
            using var session = BackgroundSession.Start(Cli, Key, "run", "sh", "-c", "while :; do sleep 0.1; done");
            KilledId = ReadId(session);
            using var attach = Cli.Start("attach", "sh", "-c", """
                echo HOLDING
                until [ -e /tmp/release-holder ]; do sleep 0.1; done
                """);
            WaitForOutput(attach, "HOLDING");

            session.Pen.Signal("KILL");
            session.WaitForExit();
            OwnerlessAttach = Cli.Run("attach", "true");
            SkippedByPenTrue = Cli.Run("run", "true");
            // A session is open while its compose.yaml is there.
            var composeFile = Path.Combine(RuntimeDir, "sessions", KilledId, "compose.yaml");
            SessionOpenAfterPenTrue = File.Exists(composeFile);

            session.RunAsAgent("touch", "/tmp/release-holder");
            LastAttach = attach.WaitForExit();
            SessionOpenAfterLastAttach = File.Exists(composeFile);
            ContainersAfterLastAttach = Docker.CountContainers(Key);
        }

        /// <summary>Attaches to a --docker session whose agent started a container.</summary>
        private void RunDocker()
        {
            using var session = BackgroundSession.Start(Cli, Key, "run", "--docker", "sh", "-c", """
                docker run -d --name pen-attach-inner alpine sleep 600 >/dev/null && echo INNER-STARTED
                until [ -e /tmp/release-agent ]; do sleep 0.1; done
                """);
            session.WaitForOutput("INNER-STARTED", TimeSpan.FromMinutes(3));
            DockerPs = Cli.Run("attach", "docker", "ps", "--format", "{{.Names}}");
            RunPaused(session.Container);
            session.RunAsAgent("touch", "/tmp/release-agent");
            session.WaitForExit();
        }

        /// <summary>Reads a session's ID from its agent container's name, &lt;key&gt;-&lt;id&gt;-agent.</summary>
        private string ReadId(BackgroundSession session) =>
            session.Container[(Key.Length + 1)..^"-agent".Length];

        /// <summary>Checks that <paramref name="command"/> is still running after <paramref name="time"/>.</summary>
        private static bool WaitsFor(RunningCommand command, TimeSpan time)
        {
            Thread.Sleep(time);
            return !command.HasExited && !command.OutputSoFar.Contains("PAUSE-RAN", StringComparison.Ordinal);
        }

        private static void WaitForOutput(RunningCommand command, string text)
        {
            if (!Polling.WaitUntil(() => command.OutputSoFar.Contains(text, StringComparison.Ordinal), WaitTimeout))
                throw new InvalidOperationException($"no \"{text}\" in time: {command.OutputSoFar}");
        }
    }
}
