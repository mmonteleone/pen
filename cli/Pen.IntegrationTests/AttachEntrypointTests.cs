namespace Pen.IntegrationTests;

/// <summary>Processes attached to a running session through pen-entrypoint (docker exec -u 0, as pen attach runs
/// it): readiness, the shared container, the end wait that keeps the session up while they run, and the signal and
/// stop-agent modes.</summary>
public sealed class AttachEntrypointTests(AttachEntrypointTests.Fixture fixture)
    : IClassFixture<AttachEntrypointTests.Fixture>
{
    private const string WaitMessage =
        "1 attached shell is still running; waiting for it to exit (Ctrl-C ends the session now)";

    private const string TwoWaitMessage =
        "2 attached shells are still running; waiting for them to exit (Ctrl-C ends the session now)";

    private const string Usage = "usage: pen-entrypoint --attach ID -- COMMAND [ARG...]";

    [Fact(DisplayName = "an attach waits until the agent phase is ready")]
    public void AnAttachWaitsForReady() =>
        Assert.True(fixture.EarlyRanBeforeReady == "", $"before ready: {fixture.EarlyRanBeforeReady}");

    [Fact(DisplayName = "...then runs")]
    public void AnAttachRunsOnceReady() =>
        Assert.True(
            fixture.Early.ExitCode == 0 && fixture.Early.HasStdoutLine("EARLY-RAN"), fixture.Early.Describe());

    [Fact(DisplayName = "an attached process sees a file the agent wrote to /tmp")]
    public void AttachedSeesTheAgentsTmp() => AssertShared("from-agent=agent-was-here");

    [Fact(DisplayName = "...has the proxy env")]
    public void AttachedHasTheProxyEnv() => AssertShared("https_proxy=http://proxy:3128");

    [Fact(DisplayName = "...is refused a domain that isn't allowed (example.com → 403 from the proxy)")]
    public void AttachedIsRefusedABlockedDomain() => AssertShared("blocked=403");

    [Fact(DisplayName = "...and reaches an allowed one (github.com → 200 through the proxy)")]
    public void AttachedReachesAnAllowedDomain()
    {
        IntegrationEnvironment.SkipIfNested(IntegrationEnvironment.NoNestedEgress);

        Assert.True(
            fixture.Shared.HasStdoutLine("allowed=200"),
            $"{fixture.Shared.Describe()}; the agent's own request: {fixture.AgentsAllowedRequest}");
    }

    [Fact(DisplayName = "an attached command's exit code passes through docker exec")]
    public void AttachedExitCodePassesThrough() =>
        Assert.True(fixture.Holder.ExitCode == 5, fixture.Holder.Describe());

    [Fact(DisplayName = "...and so does its death by a signal (128+n)")]
    public void AttachedSignalDeathPassesThrough() =>
        Assert.True(fixture.KilledAttach.ExitCode == 143, fixture.KilledAttach.Describe());

    [Fact(DisplayName = "an attach ID that has ended can be used again")]
    public void AnEndedIdIsReused() =>
        Assert.True(
            fixture.Reused.ExitCode == 0 && fixture.Reused.HasStdoutLine("REUSED"), fixture.Reused.Describe());

    [Fact(DisplayName = "an attach with the ID of one that's running is refused")]
    public void ARunningIdIsRefused() =>
        Assert.True(
            fixture.Duplicate.IsRefusal("attach holder is already running")
                && !fixture.Duplicate.Output.Contains("DUPLICATE-RAN", StringComparison.Ordinal),
            fixture.Duplicate.Describe());

    [Fact(DisplayName = "an attach whose registration can't be written (the agent filled /run/pen) is refused, "
        + "saying so, and leaves no registration")]
    public void AnUnwritableRegistrationIsRefused() =>
        Assert.True(
            fixture.Full.IsRefusal("couldn't register attach full: writing /run/pen/attach/full.pid failed")
                && !fixture.Full.Output.Contains("FULL-RAN", StringComparison.Ordinal)
                && fixture.FullLeftNoRegistration,
            fixture.Full.Describe());

    [Fact(DisplayName = "a registration is root's, 0644, and holds the PID of the attach's tini")]
    public void ARegistrationNamesTheAttachsTini() =>
        Assert.True(fixture.Registration.HasStdoutLine("0:644 tini"), fixture.Registration.Describe());

    [Theory(DisplayName = "the agent can't create, change or remove a registration")]
    [InlineData("create")]
    [InlineData("change")]
    [InlineData("remove")]
    public void TheAgentCantTamperWithRegistrations(string operation)
    {
        Assert.SkipWhen(IntegrationEnvironment.IsRootless, "rootless Docker: the agent is UID 0, which owns them");

        Assert.True(fixture.Tampering!.HasStdoutLine($"{operation}=no"), fixture.Tampering.Describe());
    }

    [Fact(DisplayName = "FIFOs in place of the registry's lock and of an attach's registration don't block an attach "
        + "(under rootless Docker the agent could put them there)")]
    public void FifosDontBlockAnAttach() =>
        Assert.True(
            fixture.Fifos.ExitCode == 0 && fixture.Fifos.HasStdoutLine("FIFO-RAN"), fixture.Fifos.Describe());

    [Fact(DisplayName = "registrations that name no running attach don't hold the session: an ended attach, a dead "
        + "PID, PID 1 with another start time, a garbled and an empty file, a process the agent started and one it "
        + "orphaned, both with their true start times, the proxy's process (PPid 0 here too, but in another "
        + "container's cgroup), a FIFO, and a link to a file naming a docker exec process")]
    public void RegistrationsOfNoRunningAttachDontCount() =>
        Assert.True(
            fixture.Forged.ExitCode == 0
                && new[]
                    {
                        "ended", "dead", "restarted", "garbled", "empty", "agents", "orphaned", "proxy", "fifo",
                        "linked",
                    }
                    .All(id => fixture.Forged.HasStdoutLine($"{id}.pid"))
                && fixture.Unheld.ExitCode == 2
                && !fixture.Unheld.Output.Contains("attached shell", StringComparison.Ordinal)
                && fixture.SecondsToEndUnheld < 10,
            $"{fixture.SecondsToEndUnheld:F1} s after the release; {fixture.Forged.Describe()}; "
                + fixture.Unheld.Describe());

    [Fact(DisplayName = "an agent that made ending a FIFO doesn't hold the session up")]
    public void AnEndingFifoDoesntHoldTheSession() =>
        Assert.True(fixture.EndingFifo.ExitCode == 7, fixture.EndingFifo.Describe());

    [Fact(DisplayName = "a session nothing attached to ends without the wait message")]
    public void ASessionWithoutAttachesDoesntWait() =>
        Assert.All(
            fixture.ExitCodes.Values,
            result => Assert.False(
                result.Output.Contains("attached shell", StringComparison.Ordinal), result.Describe()));

    [Fact(DisplayName = "the agent's container has Docker's init set off, overriding a daemon's default-init")]
    public void DockersInitIsOff() => Assert.Equal("false", fixture.InitSetting);

    [Fact(DisplayName = "a start under Docker's init is refused, saying why")]
    public void AStartUnderDockersInitIsRefused() =>
        Assert.True(
            fixture.UnderInit.IsRefusal("a session must start as the container's PID 1")
                && !fixture.UnderInit.Output.Contains("STARTED", StringComparison.Ordinal),
            fixture.UnderInit.Describe());

    [Fact(DisplayName = "a start as a user other than root is refused, saying to end on USER root")]
    public void ANonRootStartIsRefused() =>
        Assert.True(
            fixture.AsNonRoot.IsRefusal("must switch back to USER root at its end")
                && !fixture.AsNonRoot.Output.Contains("STARTED", StringComparison.Ordinal),
            fixture.AsNonRoot.Describe());

    [Fact(DisplayName = "the agent exits while attached: the container stays up")]
    public void TheContainerStaysUpWhileAttached() => Assert.True(fixture.UpDuringWait, fixture.Session.Describe());

    [Fact(DisplayName = "...pen's stderr shows the wait message")]
    public void TheWaitMessageIsShown() =>
        Assert.True(fixture.Session.Stderr.Contains(WaitMessage, StringComparison.Ordinal), fixture.Session.Describe());

    [Fact(DisplayName = "...a new attach is refused")]
    public void ANewAttachIsRefused() =>
        Assert.True(
            fixture.Late.IsRefusal("the session is ending") && !fixture.Late.Output.Contains("LATE-RAN"),
            fixture.Late.Describe());

    [Fact(DisplayName = "...and the session ends with the agent's exit code once the attached process exits")]
    public void TheSessionEndsAfterTheAttachedProcess() =>
        Assert.True(
            fixture.Session.ExitCode == 3 && fixture.SecondsToEndAfterRelease < 10,
            $"{fixture.SecondsToEndAfterRelease:F1} s after the release; {fixture.Session.Describe()}");

    [Fact(DisplayName = "...though a background job an attached process left is still running")]
    public void ABackgroundJobDoesntHoldTheSession() =>
        Assert.True(
            fixture.LeftAJob.ExitCode == 0 && fixture.LeftAJob.HasStdoutLine("LEFT") && fixture.JobRanDuringWait
                && fixture.SecondsToEndAfterRelease < 10,
            $"{fixture.SecondsToEndAfterRelease:F1} s after the release; {fixture.LeftAJob.Describe()}");

    [Fact(DisplayName = "INT to the container during the wait ends the session with the agent's exit code")]
    public void InterruptEndsTheWait() =>
        Assert.True(
            fixture.Interrupted.ExitCode == 6
                && fixture.Interrupted.Stderr.Contains(WaitMessage, StringComparison.Ordinal),
            fixture.Interrupted.Describe());

    [Fact(DisplayName = "...and an attached process ends with the container (docker exec exits 137)")]
    public void AnAttachEndsWithTheContainer() =>
        Assert.True(fixture.Ended.ExitCode == 137, fixture.Ended.Describe());

    [Theory(DisplayName = "on a terminal, an interactive login shell as the agent gives the terminal back when it "
        + "exits, so Ctrl-C ends the wait")]
    [InlineData("bash")]
    [InlineData("zsh")]
    [InlineData("fish")]
    public void CtrlCAfterAnInteractiveShellEndsTheWait(string shell)
    {
        var terminal = fixture.Terminals[shell];
        Assert.True(
            terminal.Text.Contains(WaitMessage, StringComparison.Ordinal) && terminal.ExitCode == 0,
            terminal.Describe());
    }

    [Theory(DisplayName = "--signal reaches the attached process, once")]
    [InlineData("INT")]
    [InlineData("QUIT")]
    public void SignalReachesTheAttachedProcess(string signal) =>
        Assert.True(
            fixture.SignalResults[signal].ExitCode == 0
                && fixture.Signalled.StdoutLines.Count(line => line == $"GOT-{signal}") == 1,
            $"{fixture.SignalResults[signal].Describe()}; {fixture.Signalled.Describe()}");

    [Fact(DisplayName = "--signal TERM ends it with its own exit code")]
    public void SignalTermEndsTheAttachedProcess() =>
        Assert.True(
            fixture.Signalled.ExitCode == 9 && fixture.Signalled.Stdout.Contains("GOT-TERM", StringComparison.Ordinal),
            fixture.Signalled.Describe());

    [Fact(DisplayName = "--signal refuses other signals")]
    public void SignalRefusesKill() => Assert.True(fixture.SignalKill.IsRefusal(Usage), fixture.SignalKill.Describe());

    [Fact(DisplayName = "--signal refuses an attach that hasn't registered with 3, which pen attach tries again on")]
    public void SignalRefusesAnUnknownAttach() =>
        Assert.True(
            fixture.SignalUnknown.ExitCode == 3
                && fixture.SignalUnknown.Output.Contains("attach nobody isn't registered", StringComparison.Ordinal),
            fixture.SignalUnknown.Describe());

    [Fact(DisplayName = "--signal refuses with 3 an attach whose registration is still unwritten")]
    public void SignalRefusesAnUnwrittenRegistration() =>
        Assert.True(
            fixture.SignalUnwritten.ExitCode == 3
                && fixture.SignalUnwritten.Output.Contains(
                    "attach unwritten isn't registered", StringComparison.Ordinal),
            fixture.SignalUnwritten.Describe());

    [Fact(DisplayName = "--signal refuses with 3 an attach that hasn't dropped privileges yet")]
    public void SignalRefusesAnAttachStillRoot()
    {
        Assert.SkipWhen(IntegrationEnvironment.IsRootless, "rootless Docker: the agent is UID 0 and can signal it");
        Assert.True(
            fixture.SignalRooted.ExitCode == 3
                && fixture.SignalRooted.Output.Contains(
                    "attach rooted hasn't started its command", StringComparison.Ordinal),
            fixture.SignalRooted.Describe());
    }

    [Fact(DisplayName = "--signal refuses an attach that has exited with 1")]
    public void SignalRefusesAnEndedAttach() =>
        Assert.True(
            fixture.SignalEnded.ExitCode == 1 && fixture.SignalEnded.IsRefusal("attach sig isn't running"),
            fixture.SignalEnded.Describe());

    [Fact(DisplayName = "--stop-agent stops the agent, not a process it orphaned, but leaves attached processes "
        + "running")]
    public void StopAgentLeavesAttachedProcesses() =>
        Assert.True(
            fixture.StopAgent.ExitCode == 0 && fixture.AgentStopped && fixture.AttachedSurvivedStop,
            $"{fixture.StopAgent.Describe()}; {fixture.Stopped.Describe()}");

    [Fact(DisplayName = "...the session waits for them")]
    public void StopAgentWaits() =>
        Assert.True(
            fixture.Stopped.Stderr.Contains(TwoWaitMessage, StringComparison.Ordinal), fixture.Stopped.Describe());

    [Fact(DisplayName = "...a second --stop-agent alone doesn't end the wait")]
    public void ASecondStopAgentDoesntEndTheWait() =>
        Assert.True(
            fixture.SecondStopAgent.ExitCode == 0 && fixture.AttachedSurvivedSecondStop,
            $"{fixture.SecondStopAgent.Describe()}; {fixture.Stopped.Describe()}");

    [Fact(DisplayName = "...and a hangup after both ends everything, with the exit code the agent gave on SIGHUP")]
    public void AHangupAfterBothEndsEverything() =>
        Assert.True(
            fixture.Stopped.ExitCode == 4 && fixture.SecondHolder.ExitCode == 137,
            $"{fixture.Stopped.Describe()}; {fixture.SecondHolder.Describe()}");

    [Theory(DisplayName = "--stop-agent and a hangup of the container's terminal (docker kill -s HUP, as tini passes "
        + "it on) count as one stop in any order, so the session keeps waiting for the attached process; one more "
        + "hangup then ends everything, with the exit code the agent gave on SIGHUP")]
    [InlineData(StopOrder.HangupFirst)]
    [InlineData(StopOrder.StopAgentFirst)]
    [InlineData(StopOrder.HangupBetweenTheMarkerAndStopAgent)]
    public void StopAgentAndAHangupCountAsOneStop(StopOrder order)
    {
        var stops = fixture.StopOrders[order];
        Assert.True(
            stops.StopAgent is { ExitCode: 0 } && stops.Waited && stops.Session.ExitCode == 4
                && stops.Attached.ExitCode == 137,
            $"waited: {stops.Waited}; {stops.StopAgent?.Describe()}; {stops.Session.Describe()}; "
                + stops.Attached.Describe());
    }

    [Theory(DisplayName = "a second stop that isn't part of that pair ends the wait: two hangups without "
        + "--stop-agent, or SIGTERM after --stop-agent")]
    [InlineData(StopOrder.TwoHangups)]
    [InlineData(StopOrder.StopAgentThenTerm)]
    public void ASecondStopOutsideThePairEndsTheWait(StopOrder order)
    {
        var stops = fixture.StopOrders[order];
        Assert.True(
            stops.Session.ExitCode == 4 && stops.Attached.ExitCode == 137,
            $"{stops.Session.Describe()}; {stops.Attached.Describe()}");
    }

    [Fact(DisplayName = "the agent can't create the marker of the owner's stop")]
    public void TheAgentCantMarkTheOwnersStop()
    {
        Assert.SkipWhen(IntegrationEnvironment.IsRootless, "rootless Docker: the agent is UID 0, which owns /run/pen");

        Assert.True(fixture.Tampering!.HasStdoutLine("marker=no"), fixture.Tampering.Describe());
    }

    [Theory(DisplayName = "the agent's exit code passes through")]
    [InlineData("exit 7", 7)]
    [InlineData("kill -TERM $$", 143)]
    [InlineData("kill -KILL $$", 137)]
    [InlineData("kill -INT $$", 130)]
    public void AgentExitCodesPassThrough(string script, int expected)
    {
        var result = fixture.ExitCodes[script];
        Assert.True(result.ExitCode == expected, result.Describe());
    }

    [Fact(DisplayName = "an agent's death by a signal adds no message")]
    public void AnAgentsDeathAddsNoMessage() =>
        Assert.True(
            !fixture.ExitCodes["kill -TERM $$"].Output.Contains("Terminated", StringComparison.Ordinal),
            fixture.ExitCodes["kill -TERM $$"].Describe());

    [Fact(DisplayName = "a command that isn't found exits 127")]
    public void ANotFoundCommandExits127() =>
        Assert.True(fixture.NotFound.ExitCode == 127, fixture.NotFound.Describe());

    [Fact(DisplayName = "a session's command starting with --attach is run as the command")]
    public void TheStartCantBeSteeredIntoAttach() =>
        Assert.True(
            fixture.Steered.ExitCode == 127 && !fixture.Steered.Output.Contains("STEERED", StringComparison.Ordinal),
            fixture.Steered.Describe());

    [Fact(DisplayName = "an attached command starting with - is run as the command")]
    public void AnAttachedCommandStartingWithADashIsRunAsTheCommand() =>
        Assert.True(fixture.DashCommand.ExitCode == 127, fixture.DashCommand.Describe());

    [Fact(DisplayName = "root with PEN_PHASE=agent in its env is refused, not run as the agent")]
    public void PenPhaseInTheEnvIsRefused() =>
        Assert.True(
            fixture.WithPhase.IsRefusal("refusing to run as the agent with capabilities")
                && !fixture.WithPhase.HasStdoutLine("0"),
            fixture.WithPhase.Describe());

    [Fact(DisplayName = "...as is the attached mode, reached directly")]
    public void TheAttachedModeIsntReachedDirectly() =>
        Assert.True(
            fixture.AttachedDirectly.IsRefusal(Usage) && !fixture.AttachedDirectly.HasStdoutLine("0"),
            fixture.AttachedDirectly.Describe());

    [Fact(DisplayName = "an attach ID outside a-z, 0-9 and - is refused")]
    public void ABadIdIsRefused() => Assert.True(fixture.BadId.IsRefusal(Usage), fixture.BadId.Describe());

    [Fact(DisplayName = "an attached process that runs the entrypoint again is refused, and the session isn't marked "
        + "ending")]
    public void AnAttachedProcessCantRunTheEntrypointAgain() =>
        Assert.True(
            fixture.Rerun.HasStdoutLine("rerun=1") && fixture.Rerun.HasStdoutLine("not-ending"),
            fixture.Rerun.Describe());

    private void AssertShared(string line) =>
        Assert.True(fixture.Shared.HasStdoutLine(line), $"no line \"{line}\"; {fixture.Shared.Describe()}");

    /// <summary>Runs sessions with processes attached through docker exec, recording what each step left.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

        /// <summary>How long a stop that shouldn't end the wait is given to show that it doesn't.</summary>
        private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(3);

        internal string EarlyRanBeforeReady { get; private set; } = null!;

        internal CommandResult Early { get; private set; } = null!;

        internal CommandResult Shared { get; private set; } = null!;

        internal CommandResult KilledAttach { get; private set; } = null!;

        internal CommandResult Reused { get; private set; } = null!;

        internal CommandResult Holder { get; private set; } = null!;

        /// <summary>Gets the attach that reused the running holder's ID.</summary>
        internal CommandResult Duplicate { get; private set; } = null!;

        /// <summary>Gets the attach made while the agent had filled /run/pen.</summary>
        internal CommandResult Full { get; private set; } = null!;

        /// <summary>Gets whether that attach left nothing at its registration's path.</summary>
        internal bool FullLeftNoRegistration { get; private set; }

        /// <summary>Gets the owner and mode of the holder's registration and the name of the process it
        /// names.</summary>
        internal CommandResult Registration { get; private set; } = null!;

        /// <summary>Gets create=, change= and remove= lines: whether the agent could do each to a
        /// registration; null under rootless Docker, where it could, and the probe isn't run.</summary>
        internal CommandResult? Tampering { get; private set; }

        /// <summary>Gets the attach that ran with FIFOs in place of the registry's lock and of its
        /// registration.</summary>
        internal CommandResult Fifos { get; private set; } = null!;

        /// <summary>Gets what root's writing of registrations that name no running attach printed.</summary>
        internal CommandResult Forged { get; private set; } = null!;

        /// <summary>Gets the session that had only those registrations when its agent exited.</summary>
        internal CommandResult Unheld { get; private set; } = null!;

        internal double SecondsToEndUnheld { get; private set; }

        /// <summary>Gets HostConfig.Init of a session's agent container, as JSON.</summary>
        internal string InitSetting { get; private set; } = null!;

        /// <summary>Gets the session's image started as a session's agent is, but under Docker's init.</summary>
        internal CommandResult UnderInit { get; private set; } = null!;

        /// <summary>Gets the same, but as a user other than root, as an image whose last USER isn't root
        /// starts.</summary>
        internal CommandResult AsNonRoot { get; private set; } = null!;

        internal CommandResult LeftAJob { get; private set; } = null!;

        internal bool JobRanDuringWait { get; private set; }

        internal bool UpDuringWait { get; private set; }

        internal CommandResult Late { get; private set; } = null!;

        internal double SecondsToEndAfterRelease { get; private set; }

        internal CommandResult Session { get; private set; } = null!;

        /// <summary>Gets the line the session's agent printed for its own request to github.com.</summary>
        internal string AgentsAllowedRequest =>
            Session.StdoutLines.FirstOrDefault(line => line.StartsWith("agent-allowed=", StringComparison.Ordinal))
                ?? "(none)";

        internal CommandResult Interrupted { get; private set; } = null!;

        internal CommandResult Ended { get; private set; } = null!;

        /// <summary>Gets each interactive shell's terminal, by the shell's name.</summary>
        internal Dictionary<string, PtyResult> Terminals { get; } = [];

        /// <summary>Gets each --signal's own result, by the signal's name.</summary>
        internal Dictionary<string, CommandResult> SignalResults { get; } = [];

        internal CommandResult SignalKill { get; private set; } = null!;

        internal CommandResult SignalUnknown { get; private set; } = null!;

        internal CommandResult SignalEnded { get; private set; } = null!;

        internal CommandResult SignalUnwritten { get; private set; } = null!;

        internal CommandResult SignalRooted { get; private set; } = null!;

        internal CommandResult Signalled { get; private set; } = null!;

        internal CommandResult StopAgent { get; private set; } = null!;

        /// <summary>Gets whether the session showed the wait message after the first --stop-agent: its agent had
        /// exited.</summary>
        internal bool AgentStopped { get; private set; }

        internal bool AttachedSurvivedStop { get; private set; }

        internal CommandResult Stopped { get; private set; } = null!;

        internal CommandResult SecondHolder { get; private set; } = null!;

        internal CommandResult SecondStopAgent { get; private set; } = null!;

        /// <summary>Gets whether, a few seconds after the second --stop-agent, the attached process and the container
        /// still ran.</summary>
        internal bool AttachedSurvivedSecondStop { get; private set; }

        /// <summary>Gets each session stopped twice in a given order, by the order.</summary>
        internal Dictionary<StopOrder, StoppedSession> StopOrders { get; } = [];

        internal Dictionary<string, CommandResult> ExitCodes { get; } = [];

        internal CommandResult NotFound { get; private set; } = null!;

        /// <summary>Gets the session whose agent made /run/pen/state/ending a FIFO before it exited.</summary>
        internal CommandResult EndingFifo { get; private set; } = null!;

        internal CommandResult Steered { get; private set; } = null!;

        internal CommandResult DashCommand { get; private set; } = null!;

        internal CommandResult WithPhase { get; private set; } = null!;

        internal CommandResult AttachedDirectly { get; private set; } = null!;

        internal CommandResult BadId { get; private set; } = null!;

        internal CommandResult Rerun { get; private set; } = null!;

        protected override void Prepare()
        {
            RunEndWait();
            RunWithUnheldRegistrations();
            RunInterrupt();
            foreach (var shell in new[] { "bash", "zsh", "fish" })
                Terminals[shell] = RunOnATerminal(shell);
            RunSignals();
            foreach (var order in Enum.GetValues<StopOrder>())
                StopOrders[order] = RunStops(order);
            foreach (var script in new[] { "exit 7", "kill -TERM $$", "kill -KILL $$", "kill -INT $$" })
                ExitCodes[script] = Cli.Run("run", "sh", "-c", script);
            NotFound = Cli.Run("run", "pen-no-such-command");
            EndingFifo = (Cli with { Timeout = TimeSpan.FromMinutes(2) })
                .Run("run", "sh", "-c", "mkfifo /run/pen/state/ending; exit 7");
            Steered = Cli.Run("run", "--", "--attach", "x", "--", "sh", "-c", "echo STEERED");
        }

        /// <summary>Attaches to a session in turn: before it's ready, to read what the agent shares, and a few that
        /// end or are refused; then lets the agent exit while one is attached.</summary>
        private void RunEndWait()
        {
            using var session = BackgroundSession.Start(Cli, Key, "run", "bash", "-c", """
                echo agent-was-here >/tmp/from-agent
                echo "agent-allowed=$(curl -s -m 10 -o /dev/null -w '%{http_code}' -I https://github.com)"
                until [ -e /tmp/release-agent ]; do sleep 0.1; done
                exit 3
                """);

            // The agent can remove ready, as it could keep the agent phase from writing it.
            session.RunAsAgent("sh", "-c", "until [ -e /run/pen/state/ready ]; do sleep 0.1; done");
            session.RunAsAgent("rm", "/run/pen/state/ready");
            using (var early = session.StartEntrypoint("--attach", "early", "--", "echo", "EARLY-RAN"))
            {
                Thread.Sleep(TimeSpan.FromSeconds(2));
                EarlyRanBeforeReady = early.HasExited ? $"exited: {early.OutputSoFar}" : early.OutputSoFar;
                session.RunAsAgent("touch", "/run/pen/state/ready");
                Early = early.WaitForExit();
            }

            Shared = session.RunEntrypoint("--attach", "shared", "--", "sh", "-c", """
                echo "from-agent=$(cat /tmp/from-agent)"
                echo "https_proxy=$HTTPS_PROXY"
                echo "blocked=$(curl -s -o /dev/null -w '%{http_connect}' -I https://example.com)"
                echo "allowed=$(curl -s -m 10 -o /dev/null -w '%{http_code}' -I https://github.com)"
                """);
            KilledAttach = session.RunEntrypoint("--attach", "killed", "--", "sh", "-c", "kill -TERM $$");
            Reused = session.RunEntrypoint("--attach", "killed", "--", "echo", "REUSED");
            session.RunAsRoot("sh", "-c",
                "rm /run/pen/attach.lock && mkfifo /run/pen/attach.lock /run/pen/attach/fifo.pid").RequireSuccess();
            Fifos = session.RunEntrypoint("--attach", "fifo", "--", "echo", "FIFO-RAN");
            WithPhase = session.RunEntrypointWith("PEN_PHASE=agent", "--attach", "phase", "--", "id", "-u");
            AttachedDirectly = session.RunEntrypoint("--attached", "12", "--", "id", "-u");
            BadId = session.RunEntrypoint("--attach", "Bad/ID", "--", "true");
            DashCommand = session.RunEntrypoint("--attach", "dash", "--", "--no-such-command");
            Rerun = session.RunEntrypoint("--attach", "rerun", "--", "sh", "-c", """
                pen-entrypoint --attach again -- true; echo "rerun=$?"
                test -e /run/pen/state/ending && echo ending || echo not-ending
                """);

            LeftAJob = session.RunEntrypoint("--attach", "job", "--", "sh", "-c",
                "sleep 600 >/dev/null 2>&1 & echo LEFT");
            using var holder = session.StartEntrypoint("--attach", "holder", "--", "sh", "-c", """
                echo HOLDING
                until [ -e /tmp/release-holder ]; do sleep 0.1; done
                exit 5
                """);
            if (!WaitForOutput(holder, "HOLDING"))
                throw new InvalidOperationException($"the attach didn't start: {holder.OutputSoFar}");

            Duplicate = session.RunEntrypoint("--attach", "holder", "--", "echo", "DUPLICATE-RAN");
            // /run/pen is a small tmpfs, and the agent can fill it through state/.
            session.RunAsAgent("sh", "-c", "cat /dev/zero >/run/pen/state/fill 2>/dev/null; true");
            Full = session.RunEntrypoint("--attach", "full", "--", "echo", "FULL-RAN");
            FullLeftNoRegistration = session.RunAsAgent("sh", "-c",
                "test -e /run/pen/attach/full.pid || test -L /run/pen/attach/full.pid").ExitCode == 1;
            session.RunAsAgent("rm", "/run/pen/state/fill").RequireSuccess();

            Registration = session.RunAsAgent("sh", "-c", """
                read -r pid start </run/pen/attach/holder.pid
                echo "$(stat -c %u:%a /run/pen/attach/holder.pid) $(cat "/proc/$pid/comm")"
                """);
            // Under rootless Docker the agent can do all of these, and would remove the holder's registration and
            // mark the owner's stop, so the session would end at the agent's exit instead of waiting.
            if (!IntegrationEnvironment.IsRootless)
            {
                Tampering = session.RunAsAgent("sh", "-c", """
                    echo "1 1" >/run/pen/attach/forged.pid 2>/dev/null && echo create=yes || echo create=no
                    echo "1 1" >>/run/pen/attach/holder.pid 2>/dev/null && echo change=yes || echo change=no
                    rm -f /run/pen/attach/holder.pid 2>/dev/null
                    test -e /run/pen/attach/holder.pid && echo remove=no || echo remove=yes
                    touch /run/pen/agent-stopped 2>/dev/null && echo marker=yes || echo marker=no
                    """);
            }
            InitSetting = session.Inspect("{{json .HostConfig.Init}}");
            var image = session.Inspect("{{.Config.Image}}");
            UnderInit = RunAsAStart(image, "--init");
            AsNonRoot = RunAsAStart(image, "--user", "1654:1654");

            session.RunAsAgent("touch", "/tmp/release-agent");
            session.WaitForOutput(WaitMessage, WaitTimeout);
            UpDuringWait = session.IsContainerRunning() && !session.Pen.HasExited;
            JobRanDuringWait = session.RunAsAgent("pgrep", "-f", "^sleep 600$").ExitCode == 0;
            Late = session.RunEntrypoint("--attach", "late", "--", "echo", "LATE-RAN");

            var released = DateTime.UtcNow;
            session.RunAsAgent("touch", "/tmp/release-holder");
            Holder = holder.WaitForExit();
            Session = session.WaitForExit();
            SecondsToEndAfterRelease = (DateTime.UtcNow - released).TotalSeconds;
        }

        /// <summary>Starts <paramref name="image"/> with a session's agent's capabilities and identity, and
        /// <paramref name="options"/>, to echo STARTED.</summary>
        private static CommandResult RunAsAStart(string image, params string[] options) =>
            Docker.Run(
            [
                "run", "--rm", .. options, "--network", "none", "--cap-drop", "ALL",
                "--cap-add", "CHOWN", "--cap-add", "SETUID", "--cap-add", "SETGID", "--cap-add", "SETPCAP",
                "--security-opt", "no-new-privileges:true",
                "-e", $"PEN_UID={IntegrationEnvironment.AgentUid}", "-e", $"PEN_GID={IntegrationEnvironment.AgentGid}",
                "-e", "PROJECT_DIR=/tmp", image, "echo", "STARTED",
            ]);

        /// <summary>Leaves registrations that name no running attach, written as root as only pen's docker exec
        /// could (or, under rootless Docker, the agent), then lets the agent exit.</summary>
        private void RunWithUnheldRegistrations()
        {
            using var session = BackgroundSession.Start(Cli, Key, "run", "sh", "-c", """
                sleep 600 & echo $! >/tmp/agents-child
                (sleep 601 & echo $! >/tmp/agents-orphan)
                until [ -e /tmp/release-agent ]; do sleep 0.1; done
                exit 2
                """);
            session.RunEntrypoint("--attach", "ended", "--", "true").RequireSuccess();
            Docker.Run("exec", "-d", "-u", "0", session.Container, "sleep", "602").RequireSuccess();
            // A start time is field 22 of a process's stat, the 20th after the command name's ") ". A link to a file
            // naming the docker exec process would count if it were followed.
            Forged = session.RunAsRoot("sh", "-c", """
                set -e
                start_of() { read -r stat <"/proc/$1/stat"; set -- ${stat##*) }; echo "${20}"; }
                until [ -s /tmp/agents-orphan ] && execd=$(pgrep -x -f "sleep 602"); do sleep 0.1; done
                echo "1 $(($(start_of 1) + 1))" >/run/pen/attach/restarted.pid
                echo "99999 $(start_of 1)" >/run/pen/attach/dead.pid
                echo garbage >/run/pen/attach/garbled.pid
                : >/run/pen/attach/empty.pid
                child=$(cat /tmp/agents-child) orphan=$(cat /tmp/agents-orphan)
                echo "$child $(start_of "$child")" >/run/pen/attach/agents.pid
                echo "$orphan $(start_of "$orphan")" >/run/pen/attach/orphaned.pid
                # The proxy container shares this PID namespace: its server's parent is outside this container too.
                proxy=$(pgrep -x pen-proxy | head -n 1)
                [ "$(awk '/^PPid:/ { print $2 }' "/proc/$proxy/status")" = 0 ]
                echo "$proxy $(start_of "$proxy")" >/run/pen/attach/proxy.pid
                mkfifo /run/pen/attach/fifo.pid
                echo "$execd $(start_of "$execd")" >/run/pen/exec.pid
                ln -s /run/pen/exec.pid /run/pen/attach/linked.pid
                ls /run/pen/attach
                """);

            var released = DateTime.UtcNow;
            session.RunAsAgent("touch", "/tmp/release-agent");
            Unheld = session.WaitForExit();
            SecondsToEndUnheld = (DateTime.UtcNow - released).TotalSeconds;
        }

        /// <summary>Lets the agent exit while a process is attached, then sends INT to the container, which tini
        /// passes on to the end wait as Ctrl-C on the session's terminal would reach it.</summary>
        private void RunInterrupt()
        {
            using var session = BackgroundSession.Start(Cli, Key, "run", "sh", "-c",
                "until [ -e /tmp/release-agent ]; do sleep 0.1; done; exit 6");
            using var attached = session.StartEntrypoint("--attach", "held", "--", "sleep", "600");
            WaitForRegistration(session, "held");
            session.RunAsAgent("touch", "/tmp/release-agent");
            session.WaitForOutput(WaitMessage, WaitTimeout);
            Docker.Run("kill", "-s", "INT", session.Container);
            Interrupted = session.WaitForExit();
            Ended = attached.WaitForExit();
        }

        /// <summary>Runs an interactive login shell as the agent on a terminal, exits it once a process is attached,
        /// and types Ctrl-C at the wait.</summary>
        /// <param name="shell">The shell: bash, zsh or fish.</param>
        /// <returns>The terminal.</returns>
        private PtyResult RunOnATerminal(string shell)
        {
            var pty = new Pty { TimeoutSeconds = 60 }
                .SendOn("ATTACHED", "exit\\r")
                .SendOn("waiting for it to exit", "\\x03");
            var terminal = Task.Run(() => pty.Run(Cli, "run", "bash", "-c",
                $"until [ -e /run/pen/attach/tty.pid ]; do sleep 0.1; done; echo ATTACHED; exec {shell} -il"));
            string? container = null;
            var started = Polling.WaitUntil(
                () => (container = BackgroundSession.FindAgentContainer(Key)) is not null, WaitTimeout);
            if (!started || container is null)
                throw new InvalidOperationException($"the {shell} terminal's session didn't start");
            using var attached = BackgroundSession.StartEntrypoint(container, "--attach", "tty", "--", "sleep", "600");
            return terminal.GetAwaiter().GetResult();
        }

        /// <summary>Signals an attached process, then runs --stop-agent twice with another attached, and then hangs up
        /// the container.</summary>
        private void RunSignals()
        {
            // The agent orphans a process first, so PID 1 has a child besides the agent phase.
            using var session = BackgroundSession.Start(Cli, Key, "run", "sh", "-c",
                "(sleep 600 &); trap 'exit 4' HUP; while :; do sleep 0.1; done");
            // The sleep runs in the background, where sh ignores INT and QUIT, so a signal ends only the wait.
            using var signalled = session.StartEntrypoint("--attach", "sig", "--", "sh", "-c", """
                trap 'echo GOT-INT' INT
                trap 'echo GOT-QUIT' QUIT
                trap 'echo GOT-TERM; exit 9' TERM
                echo READY
                while :; do sleep 0.1 & wait $!; done
                """);
            if (!WaitForOutput(signalled, "READY"))
                throw new InvalidOperationException($"the attach didn't start: {signalled.OutputSoFar}");
            using var second = session.StartEntrypoint("--attach", "second", "--", "sleep", "600");
            WaitForRegistration(session, "second");

            foreach (var signal in new[] { "INT", "QUIT" })
            {
                SignalResults[signal] = session.RunEntrypoint("--signal", "sig", signal);
                WaitForOutput(signalled, $"GOT-{signal}");
            }
            SignalKill = session.RunEntrypoint("--signal", "sig", "KILL");
            SignalUnknown = session.RunEntrypoint("--signal", "nobody", "TERM");
            RunUnfinishedRegistrations(session);

            StopAgent = session.RunEntrypoint("--stop-agent");
            AgentStopped = session.WaitForOutput(TwoWaitMessage, WaitTimeout);
            AttachedSurvivedStop = !signalled.HasExited && !second.HasExited && session.IsContainerRunning();

            session.RunEntrypoint("--signal", "sig", "TERM");
            Signalled = signalled.WaitForExit();
            // Its registration stays until another attach registers.
            SignalEnded = session.RunEntrypoint("--signal", "sig", "TERM");
            SecondStopAgent = session.RunEntrypoint("--stop-agent");
            Thread.Sleep(SettleTime);
            AttachedSurvivedSecondStop = !second.HasExited && session.IsContainerRunning();

            // Not required to succeed: a session that ended at the second --stop-agent is reported by the checks.
            Docker.Run("kill", "-s", "HUP", session.Container);
            Stopped = session.WaitForExit();
            SecondHolder = second.WaitForExit();
        }

        /// <summary>Stops the agent of a session with a process attached twice, in <paramref name="order"/>. A
        /// hangup of the container's terminal is sent with docker kill -s HUP, which tini passes on as it does the
        /// terminal's. When the two should count as one, it checks that the session waits, then hangs up once
        /// more.</summary>
        private StoppedSession RunStops(StopOrder order)
        {
            using var session = BackgroundSession.Start(Cli, Key, "run", "sh", "-c",
                "trap 'exit 4' HUP; echo TRAPPED; while :; do sleep 0.1; done");
            // An attach can register before the agent has set its trap, and a hangup then kills it outright.
            if (!session.WaitForOutput("TRAPPED", WaitTimeout))
                throw new InvalidOperationException($"the agent didn't start: {session.Pen.OutputSoFar}");
            using var attached = session.StartEntrypoint("--attach", "held", "--", "sleep", "600");
            WaitForRegistration(session, "held");

            // Neither is required to succeed: a session that ended at an earlier stop is reported by the checks.
            void HangUp() => Docker.Run("kill", "-s", "HUP", session.Container);
            CommandResult? stopAgent = null;
            void StopAgent() => stopAgent = session.RunEntrypoint("--stop-agent");
            void WaitForTheAgentToStop()
            {
                if (!session.WaitForOutput(WaitMessage, WaitTimeout))
                    throw new InvalidOperationException($"the agent didn't stop: {session.Pen.OutputSoFar}");
            }

            switch (order)
            {
                case StopOrder.HangupFirst:
                    HangUp();
                    WaitForTheAgentToStop();
                    StopAgent();
                    break;
                case StopOrder.StopAgentFirst:
                    StopAgent();
                    WaitForTheAgentToStop();
                    HangUp();
                    break;
                case StopOrder.HangupBetweenTheMarkerAndStopAgent:
                    // The marker as a FIFO, which an agent under rootless Docker could put there, still counts and
                    // doesn't block --stop-agent.
                    session.RunAsRoot("mkfifo", "/run/pen/agent-stopped").RequireSuccess();
                    HangUp();
                    WaitForTheAgentToStop();
                    StopAgent();
                    break;
                case StopOrder.TwoHangups:
                    HangUp();
                    WaitForTheAgentToStop();
                    HangUp();
                    break;
                case StopOrder.StopAgentThenTerm:
                    StopAgent();
                    WaitForTheAgentToStop();
                    Docker.Run("kill", "-s", "TERM", session.Container);
                    break;
            }

            var waited = false;
            if (order is not (StopOrder.TwoHangups or StopOrder.StopAgentThenTerm))
            {
                Thread.Sleep(SettleTime);
                waited = !attached.HasExited && session.IsContainerRunning();
                HangUp();
            }
            return new(waited, stopAgent, session.WaitForExit(), attached.WaitForExit());
        }

        private static bool WaitForOutput(RunningCommand command, string text) =>
            Polling.WaitUntil(() => command.OutputSoFar.Contains(text, StringComparison.Ordinal), WaitTimeout);

        /// <summary>
        /// Signals an attach whose registration is created but not yet written, then one whose registered process,
        /// as before an attach drops privileges, is still root's.
        /// </summary>
        private void RunUnfinishedRegistrations(BackgroundSession session)
        {
            session.RunAsRoot("touch", "/run/pen/attach/unwritten.pid").RequireSuccess();
            SignalUnwritten = session.RunEntrypoint("--signal", "unwritten", "INT");

            // A docker exec process, as an attach's is, whose registration the rename makes whole.
            Docker.Run("exec", "-d", "-u", "0", session.Container, "sh", "-c", """
                printf '%s %s\n' $$ "$(cut -d ' ' -f 22 /proc/$$/stat)" >/run/pen/attach/rooted.tmp
                mv /run/pen/attach/rooted.tmp /run/pen/attach/rooted.pid
                exec sleep 600
                """).RequireSuccess();
            WaitForRegistration(session, "rooted");
            SignalRooted = session.RunEntrypoint("--signal", "rooted", "INT");
            // Ended, so it doesn't hold the session's end wait.
            // Under rootless Docker the signal has already ended it, so this may find nothing to kill.
            session.RunAsRoot("sh", "-c", "kill \"$(cut -d ' ' -f 1 /run/pen/attach/rooted.pid)\" 2>/dev/null || :")
                .RequireSuccess();
        }

        /// <summary>Waits until attach <paramref name="id"/> has registered: its registration holds its PID and
        /// start time.</summary>
        private static void WaitForRegistration(BackgroundSession session, string id)
        {
            var registered = Polling.WaitUntil(
                () => session.RunAsAgent("test", "-s", $"/run/pen/attach/{id}.pid").ExitCode == 0, WaitTimeout);
            if (!registered)
                throw new InvalidOperationException($"attach {id} didn't register");
        }
    }

    /// <summary>The order in which <see cref="Fixture"/> stops a session's agent twice.</summary>
    public enum StopOrder
    {
        /// <summary>A hangup, then --stop-agent.</summary>
        HangupFirst,

        /// <summary>--stop-agent, then a hangup.</summary>
        StopAgentFirst,

        /// <summary>The marker --stop-agent creates first, then a hangup, then --stop-agent.</summary>
        HangupBetweenTheMarkerAndStopAgent,

        /// <summary>Two hangups, without --stop-agent.</summary>
        TwoHangups,

        /// <summary>--stop-agent, then SIGTERM.</summary>
        StopAgentThenTerm,
    }

    /// <summary>A session whose agent was stopped twice, with a process attached.</summary>
    /// <param name="Waited">Whether the attached process and the container still ran a few seconds after both
    /// stops, when they should count as one.</param>
    /// <param name="StopAgent">The --stop-agent, if it ran.</param>
    /// <param name="Session">The session's pen.</param>
    /// <param name="Attached">The attached process's docker exec.</param>
    internal sealed record StoppedSession(
        bool Waited, CommandResult? StopAgent, CommandResult Session, CommandResult Attached);
}
