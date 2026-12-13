using System.ComponentModel;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Events;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Health;
using Pen.Proxy.Hosting;
using Pen.Proxy.Platform;

namespace Pen.Proxy.Watching;

/// <summary>Keeps a working tree free of planted repositories: watches it, and moves aside each <c>.git</c>
/// <see cref="TreeRules"/> doesn't keep as soon as it's told of one.</summary>
/// <remarks>
/// <para>It starts watching, then scans the whole tree, which watches each directory before it lists it, and only
/// then reports ready, so nothing made before it was watching is missed. Each new directory is scanned, since a
/// directory made or moved in whole is watched only once the scanner enters it. When changes are lost or
/// notifications fail, it scans the whole tree again; when they fail, it also starts watching again (at most once each
/// <see cref="WatcherOptions.RewatchInterval"/>). When watching can't start at all, or a directory can't be watched
/// (the agent, as the same user, can use up the user's inotify instances and watches), it scans the whole tree each
/// <see cref="WatcherOptions.RewatchInterval"/> as it tries again, and reports itself behind meanwhile.</para>
/// <para>A <c>.git</c> exists until the watcher reads the change that made it and moves it: milliseconds, more after
/// lost changes. An empty <c>.git</c> file, or one pointing under the git dir's <c>modules/</c> or
/// <c>worktrees/</c> at nothing yet, both of which Git refuses, waits up to
/// <see cref="WatcherOptions.GitFilePatience"/> for its content or its directory.</para>
/// <para>When the process runs out of descriptors, the watcher waits <see cref="DescriptorBackoff"/> and scans the
/// whole tree, until a scan finishes.</para>
/// <para>It reads the changes queued in <see cref="TreeNotices"/> in order, deciding what each asks (most ask
/// nothing, and a new entry's asks nothing more once a scan that started after it was queued has looked at its path,
/// <see cref="FinishedScans"/>), and handles what they ask before it looks again at anything on the clock, which it
/// does a step at a time (<see cref="TreeScanner.RecheckDue"/>). Once ready, it reports itself not ready while it's
/// behind, and ready again once it has caught up (<see cref="WatcherHeartbeat"/>): while it scans the whole tree for
/// what lost or failed notifications, or running out of descriptors, may have left unseen, and from when they were
/// lost or failed until it starts; while a change, waiting or being handled, has waited more than
/// <see cref="WatcherOptions.MaxLag"/>; while a look again on the clock is more than that past its time; while it
/// has worked that long without a checkpoint; while the tree, or part of it, isn't watched; while it keeps or waits
/// on more <c>.git</c> files than <see cref="TreeScanner.MaxTracked"/>; while a canary sent through the running
/// watch hasn't come back within that; and, whatever else holds, while a <c>.git</c> it couldn't move aside is still
/// there. It works that out at each of <see cref="TreeScanner"/>'s checkpoints and on a
/// timer of its own, not only between pieces of work, so Pen, which pauses the agent while the watcher isn't ready,
/// sees a long piece of work as it runs.</para>
/// </remarks>
internal sealed partial class WorkingTreeWatcher : ProxyService
{
    /// <summary>How long the watcher waits, out of descriptors, before it scans again.</summary>
    public static readonly TimeSpan DescriptorBackoff = TimeSpan.FromSeconds(1);

    /// <summary>How many changes the loop reads between checkpoints when they ask nothing of it.</summary>
    private const int ReadsPerTurn = 1024;

    private readonly WatcherOptions _options;
    private readonly TreeRules _rules;
    private readonly Dictionary<string, RootPin> _kept = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RootPin> _commonDirs = new(StringComparer.Ordinal);
    private readonly ITreeNotifier _notifier;
    private readonly QuarantineNames _names;
    private readonly EventPublisher _events;
    private readonly TimeProvider _time;
    private readonly ILogger<WorkingTreeWatcher> _logger;

    // The new entries scanned for since the queue was last empty, and those skipped as already scanned.
    private int _entriesScanned;
    private int _entriesSkipped;

    public WorkingTreeWatcher(
        IOptions<ProxyOptions> options,
        ITreeNotifier notifier,
        QuarantineNames names,
        EventPublisher events,
        Readiness readiness,
        TimeProvider time,
        ILogger<WorkingTreeWatcher> logger,
        PinnedRoots pins)
        : base(TreeWatcher.ComponentName, readiness)
    {
        _options = options.Value.Watcher;
        var tree = _options.Tree
            ?? throw new InvalidOperationException("the watcher runs only with Watcher:Tree set");
        // A kept entry stays only while it's the directory the git filter was mounted over: one whose export
        // start.sh didn't mount is moved aside like any other.
        foreach (var kept in _options.Kept)
        {
            if (pins.Find(Path.Join(Path.TrimEndingDirectorySeparator(tree), kept)) is { } pin)
                _kept[kept] = pin;
        }
        // Likewise a common dir a linked worktree host Git adds may lead to.
        foreach (var commonDir in _options.CommonDirs)
        {
            if (pins.Find(commonDir) is { } pin)
                _commonDirs[commonDir] = pin;
        }
        _rules = new TreeRules(tree, _options.GitDir, _kept.Keys, _options.KeptFiles.Select(kept =>
            KeyValuePair.Create(kept.Path!, Encoding.UTF8.GetBytes(kept.Content!))), _commonDirs.Keys,
            _options.LinkDirs);
        _notifier = notifier;
        _names = names;
        _events = events;
        _time = time;
        _logger = logger;
    }

    /// <summary>What reading the queue came to.</summary>
    private enum Reading
    {
        /// <summary>Nothing was queued.</summary>
        Empty,

        /// <summary>Changes were read, and what one asked, if any, was done.</summary>
        Read,

        /// <summary>What a change asked was cut short: the process ran out of descriptors.</summary>
        OutOfDescriptors,
    }

    protected override async Task ServeAsync(CancellationToken stoppingToken)
    {
        // Scans are synchronous: off the thread that starts the host.
        await Task.Yield();
        using var notices = new TreeNotices(_rules, _options.MaxPendingNotices, _time);
        using var heartbeat = new WatcherHeartbeat(notices, Readiness, Component, _options.MaxLag, _time, _logger);
        using var scanner = new TreeScanner(
            _rules,
            _options.GitFilePatience,
            _names,
            _events,
            _time,
            _logger,
            heartbeat.Checkpoint,
            _kept,
            _commonDirs,
            heartbeat.TooManyGitFiles,
            heartbeat.NotMovedAside);
        var watch = TryWatch(notices);
        heartbeat.Watching(watch);
        scanner.Watch = watch;
        try
        {
            var watchedAt = _time.GetTimestamp();
            await ScanAllAsync(scanner, heartbeat, stoppingToken);
            var scannedAt = _time.GetTimestamp();
            // Ready only if nothing queued meanwhile has waited too long already.
            heartbeat.Serve();
            var rewatchDue = watch is null;
            var partlyWatched = false;
            while (true)
            {
                heartbeat.Checkpoint(scanner.Overdue());
                if (notices.HasFailed || notices.Lost)
                {
                    // Behind before the flags are taken, so readiness never shows the gap.
                    heartbeat.ScanningAll(true);
                    if (notices.TakeFailure() is { } failure)
                    {
                        LogWatchFailed(_logger, failure.Message);
                        rewatchDue = true;
                    }
                    if (notices.TakeLost())
                        LogNoticesLost(_logger, _options.MaxPendingNotices);
                    await ScanAllAsync(scanner, heartbeat, stoppingToken);
                    scannedAt = _time.GetTimestamp();
                    continue;
                }
                if (rewatchDue && _time.GetElapsedTime(watchedAt) >= _options.RewatchInterval)
                {
                    // The scan after a new watch starts watches each directory again, and finds what the old watch
                    // didn't report. One that can't start leaves the old, if any, and the scan is all there is until
                    // the next try.
                    heartbeat.ScanningAll(true);
                    if (TryWatch(notices) is { } started)
                    {
                        heartbeat.Watching(started);
                        scanner.Watch = started;
                        watch?.Dispose();
                        watch = started;
                        rewatchDue = false;
                        LogRewatched(_logger);
                    }
                    watchedAt = _time.GetTimestamp();
                    await ScanAllAsync(scanner, heartbeat, stoppingToken);
                    scannedAt = _time.GetTimestamp();
                    continue;
                }
                if (watch is { Complete: false } != partlyWatched)
                {
                    partlyWatched = !partlyWatched;
                    if (partlyWatched)
                        LogPartlyWatched(_logger, _options.RewatchInterval);
                    else
                        LogWatchingAll(_logger);
                }
                if (partlyWatched && _time.GetElapsedTime(scannedAt) >= _options.RewatchInterval)
                {
                    // Watches each directory again, those it couldn't watch before included.
                    await ScanAllAsync(scanner, heartbeat, stoppingToken);
                    scannedAt = _time.GetTimestamp();
                    continue;
                }
                // Changes first: a step of looking again on the clock ends once one waits.
                switch (ReadQueued(scanner, heartbeat, notices, watch, stoppingToken))
                {
                    case Reading.Read:
                        continue;
                    case Reading.OutOfDescriptors:
                        await BackOffAndScanAllAsync(scanner, heartbeat, stoppingToken);
                        scannedAt = _time.GetTimestamp();
                        continue;
                }
                var untilRecheck = scanner.UntilRecheck();
                if (untilRecheck == TimeSpan.Zero)
                {
                    if (!TryRun(scanner.RecheckDue, stoppingToken))
                    {
                        await BackOffAndScanAllAsync(scanner, heartbeat, stoppingToken);
                        scannedAt = _time.GetTimestamp();
                    }
                    continue;
                }
                var wait = Earliest(
                    rewatchDue ? _options.RewatchInterval - _time.GetElapsedTime(watchedAt) : null,
                    partlyWatched ? _options.RewatchInterval - _time.GetElapsedTime(scannedAt) : null,
                    untilRecheck);
                heartbeat.Idle(wait);
                await notices.WaitAsync(wait, stoppingToken);
                heartbeat.Busy();
            }
        }
        finally
        {
            // Nothing to report once stopping, and no canary for a watch that's gone.
            heartbeat.Dispose();
            scanner.Watch = null;
            watch?.Dispose();
        }
    }

    /// <summary>Starts watching the tree, logging rather than throwing when it can't (a tree that's gone is an
    /// <see cref="ArgumentException"/> from <see cref="FileSystemWatcher"/>).</summary>
    /// <returns>The watch, or null when it couldn't start.</returns>
    private ITreeWatch? TryWatch(TreeNotices notices)
    {
        try
        {
            return _notifier.Watch(_rules, notices);
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            LogWatchFailed(_logger, exception.Message);
            return null;
        }
    }

    /// <summary>Reads queued changes until one asks something of the scanner, which it does, or none is left, or
    /// <see cref="ReadsPerTurn"/> were read.</summary>
    private Reading ReadQueued(
        TreeScanner scanner,
        WatcherHeartbeat heartbeat,
        TreeNotices notices,
        ITreeWatch? watch,
        CancellationToken stoppingToken)
    {
        for (var read = 0; read < ReadsPerTurn; read++)
        {
            if (!notices.TryRead(out var change))
            {
                if (read > 0)
                    return Reading.Read;
                CaughtUp(scanner);
                return Reading.Empty;
            }
            var notice = change.Source == TreeNotices.ByPath
                ? _rules.NoticeFor(change.Name, (change.Mask & InotifyMask.Modify) != 0, change.Queued)
                : watch?.Resolve(change);
            if (notice is not { } asked)
                continue;
            // A scan since it was queued has done what it asks: as with a burst of moves of one directory, or the
            // nested directories mkdir -p makes, each of whose notices would scan all that's under it again.
            if (scanner.AlreadyScanned(asked))
            {
                _entriesSkipped++;
                continue;
            }
            if (asked.Kind is TreeNoticeKind.Entry)
                _entriesScanned++;
            return Handle(scanner, heartbeat, asked, stoppingToken) ? Reading.Read : Reading.OutOfDescriptors;
        }
        return Reading.Read;
    }

    /// <summary>Notes that the queue is empty: forgets the scans that could have answered what waited in it, and logs
    /// how many new entries were scanned for since it was last empty, and how many skipped.</summary>
    private void CaughtUp(TreeScanner scanner)
    {
        scanner.ForgetFinishedScans();
        if (_entriesScanned == 0 && _entriesSkipped == 0)
            return;
        LogCaughtUp(_logger, _entriesScanned, _entriesSkipped);
        _entriesScanned = 0;
        _entriesSkipped = 0;
    }

    /// <summary>Does what <paramref name="notice"/> asks, the heartbeat timing it from when it was queued.</summary>
    /// <returns>False when the process ran out of descriptors (<see cref="TryRun"/>).</returns>
    private bool Handle(
        TreeScanner scanner, WatcherHeartbeat heartbeat, TreeNotice notice, CancellationToken stoppingToken)
    {
        heartbeat.Handling(notice);
        try
        {
            return TryRun(token => scanner.Handle(notice, token), stoppingToken);
        }
        finally
        {
            heartbeat.Handled();
        }
    }

    /// <summary>Scans the whole tree, waiting <see cref="DescriptorBackoff"/> and starting again each time the
    /// process runs out of descriptors, behind meanwhile.</summary>
    private async Task ScanAllAsync(TreeScanner scanner, WatcherHeartbeat heartbeat, CancellationToken stoppingToken)
    {
        heartbeat.ScanningAll(true);
        while (!TryRun(scanner.ScanAll, stoppingToken))
            await Task.Delay(DescriptorBackoff, _time, stoppingToken);
        heartbeat.ScanningAll(false);
    }

    /// <summary>Waits <see cref="DescriptorBackoff"/>, then scans the whole tree for what running out of descriptors
    /// left unseen, behind meanwhile.</summary>
    private async Task BackOffAndScanAllAsync(
        TreeScanner scanner, WatcherHeartbeat heartbeat, CancellationToken stoppingToken)
    {
        heartbeat.ScanningAll(true);
        await Task.Delay(DescriptorBackoff, _time, stoppingToken);
        await ScanAllAsync(scanner, heartbeat, stoppingToken);
    }

    /// <summary>Runs <paramref name="work"/>, logging rather than throwing when the process runs out of
    /// descriptors.</summary>
    /// <returns>False when it ran out of descriptors, which ends what it did part way.</returns>
    private bool TryRun(Action<CancellationToken> work, CancellationToken stoppingToken)
    {
        try
        {
            work(stoppingToken);
            return true;
        }
        catch (TooManyOpenFilesException exception)
        {
            LogOutOfDescriptors(_logger, exception.Message, DescriptorBackoff);
            return false;
        }
    }

    /// <summary>Gets the earliest of the waits given, or an infinite one when none is.</summary>
    private static TimeSpan Earliest(params ReadOnlySpan<TimeSpan?> waits)
    {
        var earliest = Timeout.InfiniteTimeSpan;
        foreach (var wait in waits)
        {
            if (wait is { } due && (earliest == Timeout.InfiniteTimeSpan || due < earliest))
                earliest = due;
        }
        return earliest;
    }

    [LoggerMessage(EventId = 74, Level = LogLevel.Warning,
        Message = "watching the tree failed ({Reason}): scanning all of it")]
    private static partial void LogWatchFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 75, Level = LogLevel.Warning,
        Message = "changes were lost (more than {Capacity} waited, or the kernel's queue overflowed): scanning the "
            + "whole tree")]
    private static partial void LogNoticesLost(ILogger logger, int capacity);

    [LoggerMessage(EventId = 76, Level = LogLevel.Information, Message = "watching the tree again")]
    private static partial void LogRewatched(ILogger logger);

    [LoggerMessage(EventId = 81, Level = LogLevel.Warning,
        Message = "part of the tree can't be watched: behind, and scanning all of it each {Interval}")]
    private static partial void LogPartlyWatched(ILogger logger, TimeSpan interval);

    [LoggerMessage(EventId = 82, Level = LogLevel.Information, Message = "watching all of the tree again")]
    private static partial void LogWatchingAll(ILogger logger);

    [LoggerMessage(EventId = 83, Level = LogLevel.Debug,
        Message = "caught up: scanned for {Scanned} new entries, skipped {Skipped} already scanned")]
    private static partial void LogCaughtUp(ILogger logger, int scanned, int skipped);

    [LoggerMessage(EventId = 79, Level = LogLevel.Warning,
        Message = "out of descriptors ({Reason}): scanning the whole tree in {Backoff}")]
    private static partial void LogOutOfDescriptors(ILogger logger, string reason, TimeSpan backoff);
}
