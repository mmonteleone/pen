using Microsoft.Extensions.Logging.Abstractions;
using Pen.Proxy.Health;
using Pen.Proxy.Platform;
using Pen.Proxy.Watching;
using Pen.Shared.Control;

namespace Pen.Proxy.Tests;

/// <summary>The watcher's readiness on its own, on a clock the test moves: what makes it behind, and that its timer
/// sees that with the loop doing nothing to say so.</summary>
public sealed class WatcherHeartbeatTests : IDisposable
{
    private static readonly TimeSpan MaxLag = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Beat = MaxLag / 8;

    private readonly ManualTimeProvider _time = new(DateTimeOffset.UnixEpoch);
    private readonly Readiness _readiness = new([TreeWatcher.ComponentName], NullLogger<Readiness>.Instance);
    private readonly RecordingLoggerProvider _log = new("heartbeat");
    private readonly TreeNotices _notices;
    private readonly WatcherHeartbeat _heartbeat;

    public WatcherHeartbeatTests()
    {
        _notices = new TreeNotices(new TreeRules("/t", "/t/.git", []), capacity: 1024, _time);
        _heartbeat = new WatcherHeartbeat(
            _notices, _readiness, TreeWatcher.ComponentName, MaxLag, _time, _log.CreateLogger("heartbeat"));
    }

    public void Dispose() => _heartbeat.Dispose();

    [Fact]
    public void ReportsNothingBeforeServing()
    {
        _heartbeat.Watching(new Canaries(echo: false, _notices));
        _time.Advance(MaxLag * 3);

        Assert.Equal(new ComponentHealth(TreeWatcher.ComponentName, HealthState.Starting, null), State());
    }

    [Fact]
    public void ReportsItselfBehindWhileTheLoopGoesTooLongWithoutACheckpoint()
    {
        _heartbeat.Watching(new Canaries(echo: true, _notices));
        _heartbeat.Serve();
        Assert.Equal(HealthState.Ready, State().State);

        // One long piece of work: nothing waits, nothing is overdue, and the loop says nothing.
        _heartbeat.Busy();
        _time.Advance(MaxLag + Beat);

        Assert.Equal(Behind(WatcherHeartbeat.BusyDetail), State());
        _heartbeat.Checkpoint(TimeSpan.Zero);
        Assert.Equal(HealthState.Ready, State().State);
    }

    [Fact]
    public void ReportsItselfBehindWhileTheNoticeBeingHandledWasQueuedTooLongAgo()
    {
        _heartbeat.Watching(new Canaries(echo: true, _notices));
        _heartbeat.Serve();
        _notices.Appeared("/t/big");
        Assert.True(_notices.TryRead(out var change));
        _heartbeat.Handling(new TreeNotice(TreeNoticeKind.Entry, [.. change.Name], change.Queued));

        // Checkpoints keep coming: the scan of a large directory moved in.
        for (var at = TimeSpan.Zero; at <= MaxLag; at += Beat)
        {
            _heartbeat.Checkpoint(TimeSpan.Zero);
            _time.Advance(Beat);
        }

        Assert.Equal(Behind(WatcherHeartbeat.WaitingDetail), State());
        _heartbeat.Handled();
        _heartbeat.Checkpoint(TimeSpan.Zero);
        Assert.Equal(HealthState.Ready, State().State);
    }

    [Fact]
    public void ReportsItselfBehindWhileAQueuedNoticeWaitsTooLong_WithTheLoopSayingNothing()
    {
        _heartbeat.Watching(new Canaries(echo: true, _notices));
        _heartbeat.Serve();
        _heartbeat.Idle(Timeout.InfiniteTimeSpan);
        _notices.Appeared("/t/a");

        _time.Advance(MaxLag + Beat);

        Assert.Equal(Behind(WatcherHeartbeat.WaitingDetail), State());
    }

    [Fact]
    public void ReportsItselfBehindWhileTheLoopWakesTooLateFromAWait()
    {
        _heartbeat.Watching(new Canaries(echo: true, _notices));
        _heartbeat.Serve();
        _heartbeat.Idle(TimeSpan.FromMilliseconds(250));

        _time.Advance(TimeSpan.FromMilliseconds(250) + MaxLag + Beat);

        Assert.Equal(Behind(WatcherHeartbeat.OverdueDetail), State());
        _heartbeat.Busy();
        _heartbeat.Checkpoint(TimeSpan.Zero);
        Assert.Equal(HealthState.Ready, State().State);
    }

    [Fact]
    public void StaysReadyWhileTheLoopWaitsForANotice()
    {
        _heartbeat.Watching(new Canaries(echo: true, _notices));
        _heartbeat.Serve();
        _heartbeat.Idle(Timeout.InfiniteTimeSpan);

        _time.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(HealthState.Ready, State().State);
    }

    [Fact]
    public void ReportsItselfBehindWhileNoCanaryComesBack_AndReadyOnceOneDoes()
    {
        var canaries = new Canaries(echo: false, _notices);
        _heartbeat.Watching(canaries);
        _heartbeat.Serve();
        _heartbeat.Idle(Timeout.InfiniteTimeSpan);

        _time.Advance(MaxLag - Beat);
        Assert.Equal(HealthState.Ready, State().State);
        _time.Advance(Beat * 3);
        Assert.Equal(Behind(WatcherHeartbeat.HeldUpDetail), State());

        // Only the latest comes back: those before it came through unseen, or never will.
        _notices.Echoed(canaries.Last);
        _time.Advance(Beat);
        Assert.Equal(HealthState.Ready, State().State);
    }

    [Fact]
    public void CountsACanaryThatCouldntBeSentAsHeldUp_LoggingItOnce()
    {
        _heartbeat.Watching(new Canaries(echo: false, _notices) { Fails = true });
        _heartbeat.Serve();
        _heartbeat.Idle(Timeout.InfiniteTimeSpan);

        _time.Advance(MaxLag * 2);

        Assert.Equal(Behind(WatcherHeartbeat.HeldUpDetail), State());
        Assert.Single(_log.Messages);
    }

    [Fact]
    public void StampsAChangeWithWhenItWasQueued_WhetherOrNotACanaryIsHeldUp()
    {
        _heartbeat.Watching(new Canaries(echo: false, _notices));
        _heartbeat.Serve();
        _heartbeat.Idle(Timeout.InfiniteTimeSpan);
        _time.Advance(MaxLag * 2);
        Assert.Equal(Behind(WatcherHeartbeat.HeldUpDetail), State());

        _notices.Appeared("/t/a");

        // A canary held up holds up what's queued behind it in the same queue, which its own lateness shows.
        Assert.True(_notices.TryRead(out var change));
        Assert.Equal(_time.GetTimestamp(), change.Queued);
    }

    [Fact]
    public void ReportsItselfBehindWhileNoWatchRuns()
    {
        _heartbeat.Serve();

        Assert.Equal(Behind(WatcherHeartbeat.UnwatchedDetail), State());
        _heartbeat.Watching(new Canaries(echo: true, _notices));
        _heartbeat.Checkpoint(TimeSpan.Zero);
        Assert.Equal(HealthState.Ready, State().State);
    }

    [Fact]
    public void ReportsItselfBehindWhileTheWatchDoesntWatchEveryDirectory()
    {
        var canaries = new Canaries(echo: true, _notices) { Complete = false };
        _heartbeat.Watching(canaries);
        _heartbeat.Serve();

        Assert.Equal(Behind(WatcherHeartbeat.PartlyWatchedDetail), State());
        canaries.Complete = true;
        _time.Advance(Beat);
        Assert.Equal(HealthState.Ready, State().State);
    }

    [Fact]
    public void ReportsItselfBehindOnceAChangeIsLost_UntilTheLoopTakesIt()
    {
        _heartbeat.Watching(new Canaries(echo: true, _notices));
        _heartbeat.Serve();
        _heartbeat.Idle(Timeout.InfiniteTimeSpan);

        // The kernel's queue overflowed: an event with no watch.
        _notices.Offer(1, TreeNoticesTests.InotifyEvent(-1, InotifyMask.QueueOverflow, ""), _time.GetTimestamp());
        _time.Advance(Beat);

        Assert.Equal(Behind(WatcherHeartbeat.LostDetail), State());
        Assert.True(_notices.TakeLost());
        _time.Advance(Beat);
        Assert.Equal(HealthState.Ready, State().State);
    }

    [Fact]
    public void ReportsItselfBehindOnceNotificationsFail_UntilTheLoopTakesTheFailure()
    {
        _heartbeat.Watching(new Canaries(echo: true, _notices));
        _heartbeat.Serve();
        // At work, with no checkpoint due yet: the loop won't turn to see the failure for a while.
        _heartbeat.Busy();

        _notices.Failed(new IOException("the tree's root is no longer watched"));
        _time.Advance(Beat);

        Assert.Equal(Behind(WatcherHeartbeat.FailedDetail), State());
        Assert.NotNull(_notices.TakeFailure());
        _heartbeat.Checkpoint(TimeSpan.Zero);
        Assert.Equal(HealthState.Ready, State().State);
    }

    [Fact]
    public void SaysAWatchRefusedForWantOfPermission_ApartFromOneThatRanOut()
    {
        var canaries = new Canaries(echo: true, _notices) { Complete = false, Refused = true };
        _heartbeat.Watching(canaries);
        _heartbeat.Serve();

        Assert.Equal(Behind(WatcherHeartbeat.RefusedDetail), State());
        Assert.DoesNotContain("isn't watched", WatcherHeartbeat.RefusedDetail, StringComparison.Ordinal);
        canaries.Refused = false;
        _time.Advance(Beat);
        Assert.Equal(Behind(WatcherHeartbeat.PartlyWatchedDetail), State());
        canaries.Complete = true;
        _time.Advance(Beat);
        Assert.Equal(HealthState.Ready, State().State);
    }

    [Fact]
    public void ReportsItselfNotReadyWhileTooManyGitFilesAreKept()
    {
        _heartbeat.Watching(new Canaries(echo: true, _notices));
        _heartbeat.Serve();
        _heartbeat.Idle(Timeout.InfiniteTimeSpan);

        _heartbeat.TooManyGitFiles(true);

        Assert.Equal(Behind(WatcherHeartbeat.TooManyGitFilesDetail), State());
        Assert.Contains($"more than {TreeScanner.MaxTracked}", WatcherHeartbeat.TooManyGitFilesDetail);
        Assert.StartsWith(WatcherDetails.TooManyGitFiles, WatcherHeartbeat.TooManyGitFilesDetail);
        _time.Advance(MaxLag * 2);
        Assert.Equal(Behind(WatcherHeartbeat.TooManyGitFilesDetail), State());
        _heartbeat.TooManyGitFiles(false);
        Assert.Equal(HealthState.Ready, State().State);
    }

    [Fact]
    public void ReportsItselfNotReadyWhileAGitItCouldntMoveIsThere_AheadOfAnyOtherReason()
    {
        _heartbeat.Watching(new Canaries(echo: true, _notices));
        _heartbeat.Serve();
        _heartbeat.Idle(Timeout.InfiniteTimeSpan);
        var detail = WatcherHeartbeat.NotMovedAsideDetail("vendor/lib2/.git", "permission was denied");

        _heartbeat.NotMovedAside(("vendor/lib2/.git", "permission was denied"));

        Assert.Equal(Behind(detail), State());
        Assert.Equal("couldn't move a .git aside: vendor/lib2/.git (permission was denied)", detail);
        Assert.StartsWith(WatcherDetails.NotMovedAside + WatcherDetails.Separator, detail);
        _heartbeat.ScanningAll(true);
        _heartbeat.TooManyGitFiles(true);
        Assert.Equal(Behind(detail), State());
        _heartbeat.ScanningAll(false);
        _heartbeat.TooManyGitFiles(false);

        _heartbeat.NotMovedAside(null);

        Assert.Equal(HealthState.Ready, State().State);
    }

    [Fact]
    public void ForgetsTheCanariesOfAnEarlierWatch_AndHasNoneWithoutOne()
    {
        _heartbeat.Watching(new Canaries(echo: false, _notices));
        _heartbeat.Serve();
        _heartbeat.Idle(Timeout.InfiniteTimeSpan);
        _time.Advance(MaxLag / 2);

        _heartbeat.Watching(new Canaries(echo: true, _notices));
        _time.Advance(MaxLag * 2);
        Assert.Equal(HealthState.Ready, State().State);

        _heartbeat.Watching(new Canaries(echo: false, _notices));
        _time.Advance(MaxLag / 2);
        _heartbeat.Watching(null);
        _time.Advance(MaxLag * 2);
        Assert.Equal(Behind(WatcherHeartbeat.UnwatchedDetail), State());
    }

    [Fact]
    public void ReportsNothingOnceDisposed()
    {
        _heartbeat.Watching(new Canaries(echo: true, _notices));
        _heartbeat.Serve();
        _heartbeat.Busy();
        _heartbeat.Dispose();

        _time.Advance(MaxLag * 2);

        Assert.Equal(HealthState.Ready, State().State);
    }

    private ComponentHealth State() =>
        _readiness.Snapshot().Components.Single(component => component.Component == TreeWatcher.ComponentName);

    private static ComponentHealth Behind(string detail) =>
        new(TreeWatcher.ComponentName, HealthState.Unhealthy, detail);

    /// <summary>A watch whose canaries come back at once, or never.</summary>
    private sealed class Canaries(bool echo, TreeNotices notices) : ITreeWatch
    {
        /// <summary>Gets or sets whether each canary comes back at once.</summary>
        public bool Echo { get; set; } = echo;

        /// <summary>Gets or sets whether each canary fails to be sent.</summary>
        public bool Fails { get; init; }

        /// <summary>Gets the last canary sent.</summary>
        public long Last { get; private set; }

        public bool Complete { get; set; } = true;

        public bool Refused { get; set; }

        public void Ping(long sequence)
        {
            if (Fails)
                throw new IOException("No space left on device");
            Last = sequence;
            if (Echo)
                notices.Echoed(sequence);
        }

        public void Dispose()
        {
        }
    }
}
