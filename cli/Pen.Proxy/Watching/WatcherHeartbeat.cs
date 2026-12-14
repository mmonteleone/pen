using Microsoft.Extensions.Logging;
using Pen.Proxy.Health;
using Pen.Shared.Control;

namespace Pen.Proxy.Watching;

/// <summary>Works out whether the watcher is keeping up, and reports that as its readiness: at each of the loop's
/// checkpoints and changes of state, and on a timer of its own, so a long piece of work, or notifications held up,
/// show while they last, not once the loop gets round to saying so.</summary>
/// <remarks>
/// <para>Once serving, the watcher is behind while: it scans the whole tree; a change was lost, or notifications
/// failed, and it hasn't started scanning for what that left unseen; a change, waiting or being handled, was queued
/// more than <c>maxLag</c> ago (<see cref="TreeNotices"/>); a look again on the clock is more than that past its time,
/// or the loop, waiting, is more than that past when it was to wake; the loop is busy and hasn't reached a checkpoint
/// for more than that; no watch runs, or the one running doesn't watch every directory
/// (<see cref="ITreeWatch.Complete"/>), which the agent can cause by using up the user's inotify instances or watches,
/// so Pen pauses it; or a canary sent through the running watch (<see cref="ITreeWatch.Ping"/>) every eighth of that
/// hasn't come back after more than that, which measures the whole way from the notifier to the loop. It isn't ready,
/// either, while the scanner keeps or waits on more <c>.git</c> files than <see cref="TreeScanner.MaxTracked"/>, which
/// it checks again on the clock all the same, so Pen pauses the agent rather than let it grow that list without bound.
/// Nor is it ready, whatever else holds, while a <c>.git</c> it found couldn't be moved aside and hasn't been since
/// (<see cref="NotMovedAside"/>): Pen pauses the agent, and ends the session if that lasts.
/// </para>
/// <para>The loop calls in on its thread and the timer on the thread pool; one lock orders them, and the timer does
/// nothing once disposed.</para>
/// </remarks>
internal sealed partial class WatcherHeartbeat : IDisposable
{
    /// <summary>What it reports while the watcher scans the whole tree.</summary>
    public const string ScanningAllDetail = "behind: scanning the whole tree";

    /// <summary>What it reports while a notice has waited too long.</summary>
    public const string WaitingDetail = "behind: notifications are waiting";

    /// <summary>What it reports while a look again on the clock is overdue.</summary>
    public const string OverdueDetail = "behind: looking again on the clock is overdue";

    /// <summary>What it reports while the loop has gone too long without a checkpoint.</summary>
    public const string BusyDetail = "behind: busy without a checkpoint";

    /// <summary>What it reports while a canary hasn't come back in time.</summary>
    public const string HeldUpDetail = "behind: notifications are held up";

    /// <summary>What it reports while a change was lost and the scan for it hasn't started.</summary>
    public const string LostDetail = "behind: notifications were lost";

    /// <summary>What it reports while notifications failed and the scan for what that left unseen hasn't started.
    /// </summary>
    public const string FailedDetail = "behind: watching the tree failed";

    /// <summary>What it reports while the scanner keeps or waits on more <c>.git</c> files than it's meant to check
    /// again on the clock.</summary>
    public static readonly string TooManyGitFilesDetail =
        $"{WatcherDetails.TooManyGitFiles}: more than {TreeScanner.MaxTracked} kept or waiting";

    /// <summary>What it reports while no watch runs.</summary>
    public const string UnwatchedDetail = WatcherDetails.Unwatched;

    /// <summary>What it reports while the running watch doesn't watch every directory.</summary>
    public const string PartlyWatchedDetail = WatcherDetails.PartlyWatched;

    /// <summary>What it reports while the directories the running watch doesn't watch are only ones whose watch was
    /// refused for want of permission, until the scanner watches them on its next try.</summary>
    public const string RefusedDetail = WatcherDetails.Refused;

    private readonly Lock _gate = new();
    private readonly TreeNotices _notices;
    private readonly Readiness _readiness;
    private readonly string _component;
    private readonly TimeSpan _maxLag;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ITimer _timer;

    // The running watch, which canaries go through, if any.
    private ITreeWatch? _watch;
    private bool _pingFailing;

    private bool _serving;
    private bool _stopped;
    private bool _scanningAll;
    private bool _tooManyGitFiles;

    // What it says of a .git that couldn't be moved aside, while one is outstanding.
    private string? _notMovedAside;

    // Whether the loop is at work rather than waiting; when it last reached a checkpoint, and how overdue the scanner
    // was then; when it started waiting, and for how long it meant to (null: until a notice comes).
    private bool _busy = true;
    private long _checkpointAt;
    private TimeSpan _overdue;
    private long _idleSince;
    private TimeSpan? _idleFor;

    // When the notice being handled was queued, while one is.
    private bool _handling;
    private long _handlingQueued;

    // What it last reported, once it has.
    private bool _reported;
    private string? _behind;

    /// <summary>Starts the timer.</summary>
    /// <param name="notices">The watcher's queue, looked at for the oldest change, and where canaries are counted.
    /// </param>
    /// <param name="readiness">Where to report.</param>
    /// <param name="component">The watcher's readiness component.</param>
    /// <param name="maxLag">How far behind the watcher may fall (<see cref="Configuration.WatcherOptions.MaxLag"/>).
    /// </param>
    /// <param name="time">The clock, and the timer's.</param>
    /// <param name="logger">Where a canary that couldn't be sent is logged.</param>
    public WatcherHeartbeat(
        TreeNotices notices, Readiness readiness, string component, TimeSpan maxLag, TimeProvider time, ILogger logger)
    {
        _notices = notices;
        _readiness = readiness;
        _component = component;
        _maxLag = maxLag;
        _time = time;
        _logger = logger;
        _checkpointAt = time.GetTimestamp();
        var period = maxLag / 8;
        _timer = time.CreateTimer(static state => ((WatcherHeartbeat)state!).Beat(), this, period, period);
    }

    public void Dispose()
    {
        lock (_gate)
            _stopped = true;
        _timer.Dispose();
    }

    /// <summary>Starts reporting, now that the first scan of the whole tree is done: ready, or behind if the watcher
    /// already is.</summary>
    public void Serve()
    {
        lock (_gate)
        {
            _serving = true;
            Evaluate();
        }
    }

    /// <summary>Sets the running watch, which canaries go through, or none.</summary>
    /// <remarks>Canaries sent to an earlier watch no longer count.</remarks>
    public void Watching(ITreeWatch? watch)
    {
        lock (_gate)
        {
            _watch = watch;
            _notices.ForgetCanaries();
        }
    }

    /// <summary>Notes the loop's checkpoint (<see cref="TreeScanner"/>'s, and each turn of the loop).</summary>
    /// <param name="overdue">How long past its time the latest look again on the clock is
    /// (<see cref="TreeScanner.Overdue"/>).</param>
    /// <returns>Whether a change waits.</returns>
    public bool Checkpoint(TimeSpan overdue)
    {
        lock (_gate)
        {
            _busy = true;
            _checkpointAt = _time.GetTimestamp();
            _overdue = overdue;
            Evaluate();
        }
        return _notices.Pending;
    }

    /// <summary>Notes that the loop is scanning the whole tree, or waiting to, or no longer.</summary>
    public void ScanningAll(bool scanning)
    {
        lock (_gate)
        {
            _scanningAll = scanning;
            Evaluate();
        }
    }

    /// <summary>Notes that the scanner keeps or waits on more <c>.git</c> files than
    /// <see cref="TreeScanner.MaxTracked"/>, or no longer.</summary>
    public void TooManyGitFiles(bool tooMany)
    {
        lock (_gate)
        {
            _tooManyGitFiles = tooMany;
            Evaluate();
        }
    }

    /// <summary>Notes a <c>.git</c> that couldn't be moved aside and hasn't been since, naming it, or that none is
    /// outstanding any more.</summary>
    /// <param name="outstanding">The path of one, relative to the tree, and why it couldn't be moved; null when none is
    /// outstanding.</param>
    public void NotMovedAside((string Path, string Reason)? outstanding)
    {
        lock (_gate)
        {
            _notMovedAside = outstanding is var (path, reason) ? NotMovedAsideDetail(path, reason) : null;
            Evaluate();
        }
    }

    /// <summary>Words what it reports while the <c>.git</c> at <paramref name="path"/> couldn't be moved aside for
    /// <paramref name="reason"/>.</summary>
    public static string NotMovedAsideDetail(string path, string reason) =>
        $"{WatcherDetails.NotMovedAside}{WatcherDetails.Separator}{path} ({reason})";

    /// <summary>Notes that the loop is handling <paramref name="notice"/>, until <see cref="Handled"/>.</summary>
    public void Handling(TreeNotice notice)
    {
        lock (_gate)
        {
            _handling = true;
            _handlingQueued = notice.Queued;
        }
    }

    /// <summary>Notes that the loop is done with the notice it was handling.</summary>
    public void Handled()
    {
        lock (_gate)
            _handling = false;
    }

    /// <summary>Notes that the loop is waiting for a notice, or for <paramref name="wait"/> (infinite: no limit).
    /// </summary>
    public void Idle(TimeSpan wait)
    {
        lock (_gate)
        {
            _busy = false;
            _idleSince = _time.GetTimestamp();
            _idleFor = wait == Timeout.InfiniteTimeSpan ? null : wait;
        }
    }

    /// <summary>Notes that the loop is at work again.</summary>
    public void Busy()
    {
        lock (_gate)
        {
            _busy = true;
            _checkpointAt = _time.GetTimestamp();
        }
    }

    /// <summary>The timer: sends a canary, then reports.</summary>
    private void Beat()
    {
        lock (_gate)
        {
            if (_stopped)
                return;
            SendCanary();
            Evaluate();
        }
    }

    /// <summary>Sends the next canary through the running watch, if any. One that can't be sent still counts as
    /// sent, so it shows as held up.</summary>
    private void SendCanary()
    {
        if (_watch is not { } watch)
            return;
        try
        {
            watch.Ping(_notices.NextCanary());
            _pingFailing = false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (!_pingFailing)
                LogCanaryFailed(_logger, exception.Message);
            _pingFailing = true;
        }
    }

    /// <summary>Reports the watcher's readiness, once serving, when it changed.</summary>
    private void Evaluate()
    {
        if (!_serving || _stopped)
            return;
        var behind = Behind();
        if (_reported && string.Equals(behind, _behind, StringComparison.Ordinal))
            return;
        _reported = true;
        _behind = behind;
        _readiness.Report(_component, behind is null ? HealthState.Ready : HealthState.Unhealthy, behind);
    }

    /// <summary>Tells why the watcher is behind (see the class's remarks).</summary>
    /// <returns>Why, or null when it isn't.</returns>
    private string? Behind()
    {
        // First, so Pen sees it for as long as it lasts, whatever else holds the watcher up meanwhile.
        if (_notMovedAside is { } notMoved)
            return notMoved;
        if (_scanningAll)
            return ScanningAllDetail;
        if (_notices.Lost)
            return LostDetail;
        // The loop takes the failure only once it turns, and scans the whole tree then.
        if (_notices.HasFailed)
            return FailedDetail;
        if ((_handling && _time.GetElapsedTime(_handlingQueued) > _maxLag)
            || (_notices.OldestQueued() is { } oldest && _time.GetElapsedTime(oldest) > _maxLag))
        {
            return WaitingDetail;
        }
        if (_busy ? _overdue > _maxLag : _idleFor is { } wait && _time.GetElapsedTime(_idleSince) - wait > _maxLag)
            return OverdueDetail;
        if (_busy && _time.GetElapsedTime(_checkpointAt) > _maxLag)
            return BusyDetail;
        if (_watch is null)
            return UnwatchedDetail;
        if (!_watch.Complete)
            return _watch.Refused ? RefusedDetail : PartlyWatchedDetail;
        if (_tooManyGitFiles)
            return TooManyGitFilesDetail;
        if (CanaryLag() > _maxLag)
            return HeldUpDetail;
        return null;
    }

    /// <summary>Measures how long the oldest canary sent through the running watch that hasn't come back has been
    /// out.</summary>
    /// <returns>The time, or zero when none is out.</returns>
    private TimeSpan CanaryLag() =>
        _notices.CanaryOutSince() is { } since ? _time.GetElapsedTime(since) : TimeSpan.Zero;

    [LoggerMessage(EventId = 80, Level = LogLevel.Warning,
        Message = "couldn't send the watcher's canary ({Reason}): it's behind until one comes through")]
    private static partial void LogCanaryFailed(ILogger logger, string reason);
}
