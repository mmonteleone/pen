namespace Pen.IntegrationTests;

/// <summary>How signals end a session or reach its agent: SIGTERM to pen, a closed terminal, Ctrl-C and
/// Ctrl-\, and without a terminal, signals that reach the container.</summary>
public sealed class SessionSignalTests(SessionSignalTests.Fixture fixture) : IClassFixture<SessionSignalTests.Fixture>
{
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

    [Theory(DisplayName = "without a terminal, a signal sent to the container (as compose run forwards it) reaches "
        + "the agent once, also when it has left the process group (setsid)")]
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

    /// <summary>Sends SIGTERM to a running pen, hangs up the terminal of another, and types Ctrl-C and Ctrl-\ into
    /// a third, recording what each leaves; then, without a terminal, sends signals to the container of an agent in
    /// the entrypoint's process group and of one that left it.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        internal int ContainersAfterTerm { get; private set; }

        internal PtyResult Hangup { get; private set; } = null!;

        internal int ContainersAfterHangup { get; private set; }

        internal PtyResult Keys { get; private set; } = null!;

        /// <summary>Gets the sessions whose containers were sent signals, by the agent's wrapper: none, or
        /// setsid.</summary>
        internal Dictionary<string, CommandResult> Forwarded { get; } = [];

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
        }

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
