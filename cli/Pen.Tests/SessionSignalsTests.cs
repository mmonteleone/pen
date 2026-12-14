using System.Diagnostics;

namespace Pen.Tests;

public class SessionSignalsTests
{
    private static Process Sleeper() => Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));

    /// <summary>A stop waits for the session's pen to unpause the agent longer than that pen keeps it paused.
    /// </summary>
    [Fact]
    public void AStopWaitsForTheProxyPauseLongerThanItCanLast() =>
        Assert.True(SessionSignals.ProxyPauseWait > ProxyLivenessTiming.Default.CatchUpLimit);

    /// <summary>SIGHUP after the child started but before it was tracked still stops it.</summary>
    [Fact]
    public void AStopBetweenStartingTheChildAndTrackingItStillStopsIt()
    {
        using var signals = new SessionSignals(TimeProvider.System) { Grace = TimeSpan.FromMilliseconds(100) };
        using var child = Sleeper();
        signals.RequestStop(); // the window: started, not yet tracked
        Assert.True(signals.Stopping);
        Assert.False(child.HasExited);
        signals.Track(null, null, null, child);
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(10)), "the child kept running after a stop during startup");
    }

    [Fact]
    public void AStopRacingTrackAlwaysStopsTheChild()
    {
        var children = new List<Process>();
        try
        {
            var signalsList = new List<SessionSignals>();
            for (int i = 0; i < 20; i++)
            {
                var signals = new SessionSignals(TimeProvider.System) { Grace = TimeSpan.FromMilliseconds(100) };
                signalsList.Add(signals);
                var child = Sleeper();
                children.Add(child);
                using var go = new Barrier(2);
                var stopper = new Thread(() => { go.SignalAndWait(); signals.RequestStop(); });
                stopper.Start();
                go.SignalAndWait(TestContext.Current.CancellationToken);
                signals.Track(null, null, null, child);
                stopper.Join();
            }
            foreach (var (child, i) in children.Select((c, i) => (c, i)))
                Assert.True(child.WaitForExit(TimeSpan.FromSeconds(10)), $"child {i} kept running");
            foreach (var s in signalsList) s.Dispose();
        }
        finally
        {
            foreach (var c in children)
            {
                try { if (!c.HasExited) c.Kill(); } catch (InvalidOperationException) { }
                c.Dispose();
            }
        }
    }

    [Fact]
    public void AStopAfterTheChildIsTrackedStopsIt()
    {
        using var signals = new SessionSignals(TimeProvider.System) { Grace = TimeSpan.FromMilliseconds(100) };
        using var child = Sleeper();
        signals.Track(null, null, null, child);
        Assert.False(child.HasExited);
        signals.RequestStop();
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(10)));
    }
}

/// <summary>How a stop escalates: the container goes first, then compose gets SIGTERM after one grace and SIGKILL after another.</summary>
[Collection(nameof(LockAndProcessTests))] // FakeDocker changes PATH
public class SessionSignalsEscalationTests
{
    [Fact]
    public void AStopRemovesTheContainerFirst_ThenTerminatesAfterOneGrace_ThenKillsAfterAnother()
    {
        using var t = new TempDir();
        var term = Path.Combine(t.Path, "term");
        // The container's removal notes whether the child had already had SIGTERM.
        using var fake = new FakeDocker(t, $"if [ -e '{term}' ]; then echo after-term >> calls; fi\nexit 0\n");
        var grace = TimeSpan.FromSeconds(1);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = grace };
        // Outlives SIGTERM, noting it, as compose waiting on a container can.
        using var child = Proc.Start(Proc.CreateStartInfo("sh",
            ["-c", $"trap 'touch \"{term}\"' TERM; while :; do sleep 0.05; done"]));
        try
        {
            signals.Track("pen-test-agent", null, null, child);

            var elapsed = Stopwatch.StartNew();
            signals.RequestStop();
            while (!File.Exists(term) && elapsed.Elapsed < TimeSpan.FromSeconds(20))
                Thread.Sleep(10);
            var termSeen = elapsed.Elapsed;
            Assert.True(child.WaitForExit(TimeSpan.FromSeconds(20)), "the child kept running");
            var exited = elapsed.Elapsed;

            Assert.Equal("rm -f pen-test-agent\n", File.ReadAllText(Path.Combine(t.Path, "calls")));
            Assert.True(File.Exists(term), "the child never had SIGTERM");
            Assert.True(termSeen >= grace, $"SIGTERM came {termSeen} after the stop, before one grace ({grace})");
            Assert.True(termSeen < grace * 2, $"SIGTERM came {termSeen} after the stop, not after one grace ({grace})");
            Assert.True(exited >= grace * 2, $"the child ended {exited} after the stop, before two graces");
            Assert.Equal(128 + 9, child.ExitCode); // SIGKILL: it ignores SIGTERM
        }
        finally
        {
            // A broken escalation mustn't leave the trapping loop running.
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>A stop that came before the child was tracked still removes the container before anything else.</summary>
    [Fact]
    public void AStopBeforeTheChildIsTrackedStillRemovesTheContainerFirst()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        using var signals = new SessionSignals(TimeProvider.System) { Grace = TimeSpan.FromMilliseconds(100) };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.RequestStop();

            signals.Track("pen-test-agent", null, null, child);

            Assert.True(child.WaitForExit(TimeSpan.FromSeconds(10)), "the child kept running");
            Assert.Equal("rm -f pen-test-agent\n", File.ReadAllText(Path.Combine(t.Path, "calls")));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }
}

/// <summary>
/// How a stop goes while a pen attach holds the session's gate: the first stops only the agent, through the
/// entrypoint's --stop-agent; a second escalates as a stop without attached processes does.
/// </summary>
[Collection(nameof(LockAndProcessTests))] // FakeDocker changes PATH
public class SessionSignalsAttachedTests
{
    private const string Container = "pen-test-agent";

    private const string StopAgentCall = $"exec -u 0 {Container} /usr/local/bin/pen-entrypoint --stop-agent\n";

    private const string RemoveCall = $"rm -f {Container}\n";

    private static readonly TimeSpan Grace = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void AStopWithTheGateHeldStopsOnlyTheAgent_AndDoesntEscalate()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child);

            signals.RequestStop();

            Assert.True(signals.Stopping);
            Assert.True(WaitForCalls(t, StopAgentCall), ReadCalls(t));
            // Well past both graces, compose still runs: it's left to exit with the container.
            Assert.False(child.WaitForExit(Grace * 10), "compose was ended");
            Assert.Equal(StopAgentCall, ReadCalls(t));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    [Fact]
    public void ASecondStopWithTheGateHeldEscalates()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child);
            signals.RequestStop();
            Assert.True(WaitForCalls(t, StopAgentCall), ReadCalls(t));

            signals.RequestStop();

            Assert.True(child.WaitForExit(Timeout), "the child kept running after a second stop");
            Assert.Equal(StopAgentCall + RemoveCall, ReadCalls(t));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>Closing a terminal on Linux hangs up Pen twice at once: its process group, then its shell.</summary>
    [Fact]
    public void HangupsTogetherWithTheGateHeldStopOnlyTheAgent()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        var clock = new ManualClock();
        using var signals = new SessionSignals(clock) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child);

            signals.RequestHangup();
            clock.Advance(SessionSignals.HangupWindow / 2);
            signals.RequestHangup();
            clock.Advance(SessionSignals.HangupWindow / 2 - TimeSpan.FromTicks(1));
            signals.RequestHangup(); // still within the window of the first

            Assert.True(WaitForCalls(t, StopAgentCall), ReadCalls(t));
            Assert.False(child.WaitForExit(Grace * 10), "compose was ended");
            Assert.Equal(StopAgentCall, ReadCalls(t));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    [Fact]
    public void AHangupAfterTheWindowWithTheGateHeldEscalates()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        var clock = new ManualClock();
        using var signals = new SessionSignals(clock) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child);
            signals.RequestHangup();
            Assert.True(WaitForCalls(t, StopAgentCall), ReadCalls(t));

            clock.Advance(SessionSignals.HangupWindow);
            signals.RequestHangup();

            Assert.True(child.WaitForExit(Timeout), "the child kept running after a later hangup");
            Assert.Equal(StopAgentCall + RemoveCall, ReadCalls(t));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>Only hangups are merged: a SIGTERM right after one is a second stop.</summary>
    [Fact]
    public void ASigtermRightAfterAHangupWithTheGateHeldEscalates()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var signals = new SessionSignals(new ManualClock()) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child);
            signals.RequestHangup();
            Assert.True(WaitForCalls(t, StopAgentCall), ReadCalls(t));

            signals.RequestStop();

            Assert.True(child.WaitForExit(Timeout), "the child kept running after a SIGTERM");
            Assert.Equal(StopAgentCall + RemoveCall, ReadCalls(t));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>A clock that moves only when told to.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    /// <summary>The gate a session makes at its start is there but unheld until something attaches.</summary>
    [Fact]
    public void AStopWithTheGateUnheldEscalatesAsBefore()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        File.WriteAllText(gate, "");
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child);

            signals.RequestStop();

            Assert.True(child.WaitForExit(Timeout), "the child kept running");
            Assert.Equal(RemoveCall, ReadCalls(t));
            using var free = FileLock.TryTake(gate, exclusive: true);
            Assert.NotNull(free);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>A session started by a Pen that made no gate.</summary>
    [Fact]
    public void AStopWithoutAGateEscalatesAsBefore_AndMakesNone()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child);

            signals.RequestStop();

            Assert.True(child.WaitForExit(Timeout), "the child kept running");
            Assert.Equal(RemoveCall, ReadCalls(t));
            Assert.False(File.Exists(gate));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>A gate that can't be opened doesn't keep the stop from taking effect.</summary>
    [Fact]
    public void AStopWithAGateThatCantBeOpenedEscalatesAsBefore()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = t.Sub("attach.lock");
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child);

            signals.RequestStop();

            Assert.True(child.WaitForExit(Timeout), "the child kept running");
            Assert.Equal(RemoveCall, ReadCalls(t));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>A stop that came before the child was tracked still stops only the agent once it is.</summary>
    [Fact]
    public void AStopBeforeTheChildIsTrackedWithTheGateHeldStopsOnlyTheAgent()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.RequestStop();

            signals.Track(Container, gate, t.Path, child);

            Assert.True(WaitForCalls(t, StopAgentCall), ReadCalls(t));
            Assert.False(child.WaitForExit(Grace * 10), "compose was ended");
            Assert.Equal(StopAgentCall, ReadCalls(t));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>
    /// An agent that couldn't be stopped (the container already gone, say) mustn't leave the stop without effect.
    /// </summary>
    [Fact]
    public void AStopAgentThatFailsEscalates()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "case $1 in exec) exit 1 ;; esac\nexit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child);

            signals.RequestStop();

            Assert.True(child.WaitForExit(Timeout), "the child kept running");
            Assert.Equal(StopAgentCall + RemoveCall, ReadCalls(t));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>
    /// docker exec fails in a paused container, so a stop while pen worktree add or remove has the repo's docker
    /// sessions paused, holding worktree-admin.lock exclusive, waits for the unpause and then stops only the agent.
    /// </summary>
    [Fact]
    public void AStopWhileTheSessionIsPausedWaitsForTheUnpause_AndStopsOnlyTheAgent()
    {
        using var t = new TempDir();
        var paused = Path.Combine(t.Path, "paused");
        File.WriteAllText(paused, "");
        using var fake = new FakeDocker(t, "case $1 in exec) [ ! -e paused ] || exit 1 ;; esac\nexit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var pausing = FileLock.TryTake(SessionPause.GetAdminLockFile(t.Path), exclusive: true);
        Assert.NotNull(pausing);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child);

            signals.RequestStop();

            Assert.False(child.WaitForExit(Grace * 10), "compose was ended while the session was paused");
            Assert.Equal("", ReadCalls(t));
            File.Delete(paused);
            pausing.Dispose();
            Assert.True(WaitForCalls(t, StopAgentCall), ReadCalls(t));
            Assert.False(child.WaitForExit(Grace * 10), "compose was ended");
            Assert.Equal(StopAgentCall, ReadCalls(t));
        }
        finally
        {
            pausing.Dispose();
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>
    /// A session without Docker-in-Docker, which pen worktree add and remove don't pause, is tracked with no dir for
    /// worktree-admin.lock: its stop doesn't wait for that lock, held exclusive, and stops only the agent at once.
    /// </summary>
    [Fact]
    public void AStopOfASessionWithoutDocker_DoesntWaitForWorktreeAdmin()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var pausing = FileLock.TryTake(SessionPause.GetAdminLockFile(t.Path), exclusive: true);
        Assert.NotNull(pausing);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, adminLockDir: null, child);

            signals.RequestStop();

            Assert.True(WaitForCalls(t, StopAgentCall), ReadCalls(t));
            Assert.False(child.WaitForExit(Grace * 10), "compose was ended");
            Assert.Equal(StopAgentCall, ReadCalls(t));
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>
    /// A stop while the session's own pen holds the agent paused because its proxy isn't ready (which
    /// worktree-admin.lock doesn't keep off) tries the exec again once that pause is over, and stops only the agent.
    /// </summary>
    [Fact]
    public void AStopWhileProxyLivenessHoldsThePauseTriesAgainOnceItsOver_AndStopsOnlyTheAgent()
    {
        using var t = new TempDir();
        var marker = Path.Combine(t.Path, "proxy-paused");
        var stoppedAgent = Path.Combine(t.Path, "stopped-agent");
        File.WriteAllText(marker, "");
        using var fake = new FakeDocker(t, $$"""
            case "$*" in
              "exec "*) [ -e '{{marker}}' ] && exit 1; : > '{{stoppedAgent}}'; exit 0 ;;
              "ps -a "*"status=paused"*) [ -e '{{marker}}' ] && echo {{Container}}; exit 0 ;;
            esac
            exit 0

            """);
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child, marker);

            signals.RequestStop();

            Assert.True(WaitForCount(t, StopAgentCall, 2), ReadCalls(t));
            Assert.False(child.WaitForExit(Grace * 10), "compose was ended while the proxy's pause held");
            // Wait for the exec that succeeds rather than for one more call: the retry can come between the
            // marker's removal and a count taken after it.
            File.Delete(marker);
            Assert.True(WaitForFile(stoppedAgent), ReadCalls(t));
            var stopped = CountCalls(t, StopAgentCall);
            Assert.False(child.WaitForExit(Grace * 10), "compose was ended");
            Assert.Equal(stopped, CountCalls(t, StopAgentCall));
            Assert.DoesNotContain(RemoveCall, ReadCalls(t), StringComparison.Ordinal);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>
    /// A stop whose exec fails while the session's own pen holds the agent paused, which that pen then ends before the
    /// stop looks, tries the exec again at once, and stops only the agent.
    /// </summary>
    [Fact]
    public void AStopWhoseExecFailsJustBeforeTheProxysPauseEndsTriesAgain_AndStopsOnlyTheAgent()
    {
        using var t = new TempDir();
        var marker = Path.Combine(t.Path, "proxy-paused");
        var tried = Path.Combine(t.Path, "tried");
        using var fake = new FakeDocker(t, $$"""
            case "$*" in
              "exec "*) [ -e '{{tried}}' ] && exit 0; : > '{{tried}}'; exit 1 ;;
              "ps -a "*"status=running"*) echo {{Container}}; exit 0 ;;
            esac
            exit 0

            """);
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child, marker);

            signals.RequestStop();

            Assert.True(WaitForCount(t, StopAgentCall, 2), ReadCalls(t));
            Assert.False(child.WaitForExit(Grace * 10), "compose was ended");
            Assert.Equal(2, CountCalls(t, StopAgentCall));
            Assert.DoesNotContain(RemoveCall, ReadCalls(t), StringComparison.Ordinal);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>A stop whose exec fails again in a running agent escalates after the one more try.</summary>
    [Fact]
    public void AStopWhoseExecFailsTwiceInARunningAgentEscalates()
    {
        using var t = new TempDir();
        var marker = Path.Combine(t.Path, "proxy-paused");
        using var fake = new FakeDocker(t, $$"""
            case "$*" in
              "exec "*) exit 1 ;;
              "ps -a "*"status=running"*) echo {{Container}}; exit 0 ;;
            esac
            exit 0

            """);
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child, marker);

            signals.RequestStop();

            Assert.True(child.WaitForExit(Timeout), "the child kept running");
            Assert.Equal(2, CountCalls(t, StopAgentCall));
            Assert.Contains(RemoveCall, ReadCalls(t), StringComparison.Ordinal);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>A stop-agent that fails after compose has exited leaves the ended child alone.</summary>
    [Fact]
    public void AStopAgentThatFailsAfterTheChildEndedDoesNothingMore()
    {
        using var t = new TempDir();
        var release = Path.Combine(t.Path, "release");
        // An exec still waiting when the temp dir is deleted ends then, so the test leaves no process behind.
        using var fake = new FakeDocker(t,
            $"case $1 in exec) until [ -e '{release}' ] || [ ! -d '{t.Path}' ]; do sleep 0.05; done; exit 1 ;; esac\n" +
            "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var child = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, child);
            signals.RequestStop();
            Assert.True(WaitForCalls(t, StopAgentCall), ReadCalls(t));
            child.Kill();
            child.WaitForExit();
            signals.Untrack();

            File.WriteAllText(release, "");

            Thread.Sleep(Grace * 10);
            Assert.Equal(StopAgentCall, ReadCalls(t));
        }
        finally
        {
            File.WriteAllText(release, "");
            if (!child.HasExited)
                child.Kill();
        }
    }

    /// <summary>
    /// Compose can die of the terminal's hangup before Pen's handler runs: the agent is stopped then, and that
    /// hangup, arriving after, does nothing more.
    /// </summary>
    [Fact]
    public void ComposeExitingBeforeAnyStopStopsTheAgent_AndOnlyASecondStopEndsTheWait()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var compose = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        using var wait = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, compose);
            compose.Kill();
            compose.WaitForExit();

            Assert.True(signals.TrackContainerWait(wait));

            Assert.True(signals.Stopping);
            Assert.True(WaitForCalls(t, StopAgentCall), ReadCalls(t));
            signals.RequestStop();
            Assert.False(wait.WaitForExit(Grace * 10), "the first stop ended the wait");
            Assert.Equal(StopAgentCall, ReadCalls(t));
            signals.RequestStop();
            Assert.True(wait.WaitForExit(Timeout), "the wait kept running after a second stop");
            Assert.Equal(StopAgentCall + RemoveCall, ReadCalls(t));
        }
        finally
        {
            if (!wait.HasExited)
                wait.Kill();
        }
    }

    [Fact]
    public void ComposeExitingAfterAStopStoppedTheAgentDoesntStopItAgain_AndASecondStopEndsTheWait()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var compose = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        using var wait = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, compose);
            signals.RequestStop();
            Assert.True(WaitForCalls(t, StopAgentCall), ReadCalls(t));
            compose.Kill();
            compose.WaitForExit();

            Assert.True(signals.TrackContainerWait(wait));

            Assert.False(wait.WaitForExit(Grace * 10), "the wait was ended");
            Assert.Equal(StopAgentCall, ReadCalls(t));
            signals.RequestStop();
            Assert.True(wait.WaitForExit(Timeout), "the wait kept running after a second stop");
            Assert.Equal(StopAgentCall + RemoveCall, ReadCalls(t));
        }
        finally
        {
            if (!wait.HasExited)
                wait.Kill();
        }
    }

    /// <summary>A docker wait that outlives the container's removal still ends, after the graces.</summary>
    [Fact]
    public void ASecondStopSignalsTheWaitAfterRemovingTheContainer()
    {
        using var t = new TempDir();
        var term = Path.Combine(t.Path, "term");
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var compose = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        using var wait = Proc.Start(Proc.CreateStartInfo("sh",
            ["-c", $"trap 'touch \"{term}\"; exit 1' TERM; while :; do sleep 0.05; done"]));
        try
        {
            signals.Track(Container, gate, t.Path, compose);
            compose.Kill();
            compose.WaitForExit();
            Assert.True(signals.TrackContainerWait(wait));
            Assert.True(WaitForCalls(t, StopAgentCall), ReadCalls(t));

            signals.RequestStop();
            signals.RequestStop();

            Assert.True(wait.WaitForExit(Timeout), "the wait kept running");
            Assert.True(File.Exists(term), "the wait never had SIGTERM");
            Assert.Equal(StopAgentCall + RemoveCall, ReadCalls(t));
        }
        finally
        {
            if (!wait.HasExited)
                wait.Kill();
        }
    }

    /// <summary>A stop that's removing the container leaves nothing to wait for, and the agent isn't stopped.</summary>
    [Fact]
    public void AfterAStopRemovedTheContainerItIsntWaitedFor()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "exit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        File.WriteAllText(gate, "");
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var compose = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        using var wait = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, compose);
            signals.RequestStop();
            Assert.True(compose.WaitForExit(Timeout), "compose kept running");
            using var attached = FileLock.TryTake(gate, exclusive: false); // attached just after the stop

            Assert.False(signals.TrackContainerWait(wait));

            Thread.Sleep(Grace * 5);
            Assert.Equal(RemoveCall, ReadCalls(t));
        }
        finally
        {
            if (!wait.HasExited)
                wait.Kill();
        }
    }

    /// <summary>An agent that couldn't be stopped once compose had exited mustn't leave the session waiting.</summary>
    [Fact]
    public void AStopAgentThatFailsWhileWaitingEndsTheWait()
    {
        using var t = new TempDir();
        using var fake = new FakeDocker(t, "case $1 in exec) exit 1 ;; esac\nexit 0\n");
        var gate = Path.Combine(t.Path, "attach.lock");
        using var attached = FileLock.TryTake(gate, exclusive: false);
        using var signals = new SessionSignals(TimeProvider.System) { Grace = Grace };
        using var compose = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        using var wait = Proc.Start(Proc.CreateStartInfo("sleep", ["30"]));
        try
        {
            signals.Track(Container, gate, t.Path, compose);
            compose.Kill();
            compose.WaitForExit();

            Assert.True(signals.TrackContainerWait(wait));

            Assert.True(wait.WaitForExit(Timeout), "the wait kept running");
            Assert.Equal(StopAgentCall + RemoveCall, ReadCalls(t));
        }
        finally
        {
            if (!wait.HasExited)
                wait.Kill();
        }
    }

    private static string ReadCalls(TempDir t)
    {
        var calls = Path.Combine(t.Path, "calls");
        return File.Exists(calls) ? File.ReadAllText(calls) : "";
    }

    private static int CountCalls(TempDir t, string call) =>
        ReadCalls(t).Split('\n').Count(line => line + "\n" == call);

    private static bool WaitForFile(string path)
    {
        var elapsed = Stopwatch.StartNew();
        while (!File.Exists(path) && elapsed.Elapsed < Timeout)
            Thread.Sleep(10);
        return File.Exists(path);
    }

    private static bool WaitForCount(TempDir t, string call, int count)
    {
        var elapsed = Stopwatch.StartNew();
        while (CountCalls(t, call) < count && elapsed.Elapsed < Timeout)
            Thread.Sleep(10);
        return CountCalls(t, call) >= count;
    }

    private static bool WaitForCalls(TempDir t, string expected)
    {
        var elapsed = Stopwatch.StartNew();
        while (ReadCalls(t) != expected && elapsed.Elapsed < Timeout)
            Thread.Sleep(10);
        return ReadCalls(t) == expected;
    }
}
