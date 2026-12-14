namespace Pen.IntegrationTests;

/// <summary>
/// Sessions whose agent runs a loop against pen-proxy from its first moment, before pen has had an answer from the
/// proxy: the agent is paused (as Docker shows it from the host), and the proxy's third stop ends the session before
/// the loop does.
/// </summary>
public sealed class ProxyLivenessLoopSessionTests(
    ProxyLivenessLoopSessionTests.KilledFromTheStart killed, ProxyLivenessLoopSessionTests.StoppedBriefly stopped)
    : IClassFixture<ProxyLivenessLoopSessionTests.KilledFromTheStart>,
        IClassFixture<ProxyLivenessLoopSessionTests.StoppedBriefly>
{
    [Fact(DisplayName = "an agent that kills pen-proxy again and again from its first moment is paused, and its " +
        "third stop ends the session")]
    public void AKillLoopFromTheStartIsPausedAndEndsTheSession() => killed.AssertPausedAndEnded();

    [Fact(DisplayName = "an agent that stops pen-proxy with SIGSTOP again and again, each time for less than the " +
        "status deadline, is paused, and its third stop ends the session")]
    public void ShortStopsArePausedAndEndTheSession() => stopped.AssertPausedAndEnded();

    /// <summary>A session whose agent starts its loop at once, then tells the host, which watches for the agent's
    /// pause.</summary>
    public abstract class LoopFixture : ProxyLivenessSessionTests.LivenessFixture
    {
        /// <summary>One turn of the loop.</summary>
        private protected abstract string Turn { get; }

        /// <summary>How many turns the loop takes, unpaused, well past three stops of the proxy.</summary>
        private protected abstract int Turns { get; }

        private protected override string Opening => "";

        private protected override string Script => $$"""
            ( for i in $(seq {{Turns}}); do {{Turn}}; done; echo "loop: done" ) &
            touch $hs/ready
            wait
            """;

        /// <summary>Asserts the agent was paused, and the proxy's third stop ended the session before the agent's
        /// loop did.</summary>
        internal void AssertPausedAndEnded()
        {
            Assert.True(PausedIn("loop"), Summary());
            Assert.True(Session.Output.Contains(ProxyLivenessSessionTests.Paused, StringComparison.Ordinal),
                Summary());
            Assert.True(Session.ExitCode != 0, Summary());
            Assert.True(Session.Output.Contains(
                "pen: error: the session's proxy stopped 3 times, so the session is ending", StringComparison.Ordinal),
                Summary());
            Assert.False(Session.OutputLines.Contains("loop: done"), Summary());
        }

        private protected override void RunHost(RunningCommand agent) =>
            WatchPause("loop", () => { }, TimeSpan.FromSeconds(60));
    }

    /// <summary>The agent kills every pen-proxy it finds, as fast as it can find them, so none lives long enough to
    /// answer pen.</summary>
    public sealed class KilledFromTheStart : LoopFixture
    {
        private protected override string Turn => "signal_proxy 9 $(server) 2> /dev/null; sleep 0.02";

        private protected override int Turns => 1500;
    }

    /// <summary>The agent stops pen-proxy for 0.8 s and lets it go on for 0.25 s, again and again: each stop is shorter
    /// than the 1 s pen gives a status.</summary>
    public sealed class StoppedBriefly : LoopFixture
    {
        private protected override string Turn =>
            "p=$(server); signal_proxy STOP $p 2> /dev/null; sleep 0.8; signal_proxy CONT $p 2> /dev/null; sleep 0.25";

        private protected override int Turns => 200;
    }
}
