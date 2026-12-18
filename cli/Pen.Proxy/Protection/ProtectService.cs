using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Events;
using Pen.Proxy.Platform;
using Pen.Proxy.Health;
using Pen.Proxy.Hosting;
using Pen.Shared.Control;

namespace Pen.Proxy.Protection;

/// <summary>Watches the mounts start.sh made in the target's mount namespace to protect paths, records and publishes
/// each path whose protection is lost, and fails pen-proxy so start.sh protects a path again once there's something
/// there it protects.</summary>
/// <remarks>
/// <para>
/// On Linux, a host that replaces a protected file or directory (a rename over it, as an editor's save does, or an
/// unlink and a new file, as a checkout does) or removes it takes the agent's mount on it away, in every mount
/// namespace, and a rename carries it along to the new path; so the agent could write what's at the path now. Every
/// <see cref="ProtectOptions.CheckInterval"/> this looks at the target's mount table (<see cref="ProtectMountCheck"/>),
/// and once a path's mount isn't on top there, or is writable where the path is made read-only, takes each path made
/// read-only that took away (the path, or each below a directory bound over itself) as lost: a file or directory the
/// agent opened there while it was unprotected stays writable to it once it's protected again, so the session's end
/// lists them.
/// </para>
/// <para>
/// The session's list of them is the record (<see cref="ProtectRecord"/>, in the events dir), which this writes, whole,
/// before it publishes <see cref="ProtectLost"/> for any of them and before it fails for any: the event log can rotate
/// and drop events, the record does neither. A record it can't write leaves it not ready, so pen pauses the agent,
/// until it can.
/// </para>
/// <para>
/// Then, once any path no mount protects is something pen-mount protects, it fails with
/// <see cref="ProxyExitCodes.Reprotect"/>: Docker restarts pen-proxy, and start.sh protects the path again (pen-mount
/// leaves the mounts still in place as they are, makes one it left writable read-only, and protects nothing where
/// nothing is there or what's there is something it refuses). A path with nothing there (start.sh found nothing, or
/// the host removed it), or with something pen-mount refuses (a symlink, a FIFO, or a file where a directory was bound
/// over itself), is left unprotected, reported in its readiness's detail and looked at as often.
/// </para>
/// <para>
/// A path can lose its mount while no run of pen-proxy watches it, from the last look of one to start.sh's protecting
/// it again for the next, and the agent can stop pen-mount, or this, before either says so. So each run records which
/// mount protected each path (<see cref="IProtectTarget.IdentifyMountAt"/>), and a run that finds a record, a restart,
/// takes as lost each path the record had protected that no mount protects now, or that another mount does
/// (<see cref="ProtectMountCheck.TakeLostSince"/>); where the kernel can't tell a mount made again from the one that
/// was there (no ID that's never reused, before Linux 6.8), each such path is taken as possibly lost
/// (<see cref="ProtectLoss.Unverified"/>). The session's first run writes the record before its first look, so a run
/// after one stopped before it looked doesn't take itself for the first.
/// </para>
/// <para>
/// The agent can bring a failure about (through another spelling of a protected file on a host that folds names, or by
/// making a path that was gone), so pen counts these exits, unlike the git filter's remounts, once a session has had
/// its share. While the table can't be read and the target lives, it isn't ready, so pen pauses the agent; a target
/// that's gone takes its mounts with it, which is nothing to make again.
/// </para>
/// </remarks>
internal sealed partial class ProtectService(
    IProtectTarget target,
    IOptions<ProxyOptions> options,
    EventPublisher events,
    TimeProvider time,
    Readiness readiness,
    ILogger<ProtectService> logger)
    : ProxyService(ProtectWatch.ComponentName, readiness)
{
    protected override async Task ServeAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        var protect = settings.Protect;
        var tree = Path.TrimEndingDirectorySeparator(settings.Watcher.Tree!);
        var check = new ProtectMountCheck(protect.Paths, target, Native.TryStatEntry);
        var recordPath = Path.Combine(settings.Events.Directory!, ProtectRecord.FileName);
        var runStarted = time.GetUtcNow();
        var (restart, previous) = await ReadRecordAsync(recordPath, check, tree);
        if (!restart && await TryWriteRecordAsync(recordPath, check.ToRecord(tree, runStarted)) is { } failure)
            LogRecordUnwritable(logger, recordPath, failure);

        List<(string Path, ProtectLoss Reason)> unpublished = [];
        HashSet<string> lostNow = new(StringComparer.Ordinal);
        string? readyDetail = null;
        var first = true;
        var changed = false;
        var unreadable = false;
        var unwritable = false;
        while (true)
        {
            bool gone;
            try
            {
                gone = TakeLost(
                    check, target.ReadMounts(), first, restart ? previous : null, restart, lostNow, unpublished);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!target.IsGone())
                {
                    if (!unreadable)
                        LogMountsUnreadable(logger, ex.Message);
                    unreadable = true;
                    Readiness.Report(Component, HealthState.Unhealthy, "can't read its target's mounts");
                }
                await Task.Delay(protect.CheckInterval, time, stoppingToken);
                continue;
            }

            unreadable = false;
            if (gone)
            {
                await Task.Delay(protect.CheckInterval, time, stoppingToken);
                continue;
            }
            changed |= first || lostNow.Count > 0;
            first = false;

            // The record changes only at the first look and with a loss, and it's written before the loss is
            // published or pen-proxy fails for it, so the next run and the session's end start from it.
            if (changed)
            {
                if (await TryWriteRecordAsync(recordPath, check.ToRecord(tree, runStarted)) is { } writeFailure)
                {
                    if (!unwritable)
                        LogRecordUnwritable(logger, recordPath, writeFailure);
                    unwritable = true;
                    Readiness.Report(Component, HealthState.Unhealthy, "can't write its record of protect's mounts");
                    await Task.Delay(protect.CheckInterval, time, stoppingToken);
                    continue;
                }
                unwritable = false;
            }
            // Published before pen-proxy fails for any of them: the event log's writer stops last, writing them.
            foreach (var (path, reason) in unpublished)
                events.Publish(new ProtectLost(time.GetUtcNow(), tree, path[(tree.Length + 1)..], reason));
            unpublished.Clear();

            var look = check.LookAtUnprotected();
            foreach (var path in check.NewlyRefused)
                LogRefused(logger, path);
            if (look.Protectable is { } back)
            {
                if (lostNow.Contains(back))
                {
                    throw new ServiceEndedException(
                        $"lost {back}",
                        $"the mount protecting {back} is no longer on top there in its target, or is writable (the " +
                        "host replaced, removed or renamed it or a directory above it); start.sh protects it again",
                        ProxyExitCodes.Reprotect);
                }
                LogProtectable(logger, back);
                throw new ServiceEndedException(
                    $"to protect {back}",
                    $"{back} is there again, which start.sh protects",
                    ProxyExitCodes.Reprotect);
            }
            if (changed || look.Changed)
                readyDetail = DescribeUnprotected(check);
            changed = false;
            lostNow.Clear();
            Readiness.Report(Component, HealthState.Ready, readyDetail);
            await Task.Delay(protect.CheckInterval, time, stoppingToken);
        }
    }

    /// <summary>Reads the record the run before this one in the session left.</summary>
    /// <returns>Whether there's one, so this run is a restart; and the record, or null where there's none or it
    /// can't be read as one for these paths.</returns>
    private async Task<(bool Restart, ProtectRecord? Record)> ReadRecordAsync(
        string path, ProtectMountCheck check, string tree)
    {
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, CancellationToken.None);
        }
        catch (FileNotFoundException)
        {
            return (false, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogRecordUnreadable(logger, path, ex.Message);
            return (true, null);
        }
        if (bytes.Length <= ProtectRecord.MaxBytes && ProtectRecord.Parse(bytes) is { } record
            && check.IsRecordOfThese(record, tree))
        {
            return (true, record);
        }
        LogRecordUnreadable(logger, path, "it isn't a record of the paths proxy.json protects");
        return (true, null);
    }

    /// <summary>Writes <paramref name="record"/> at <paramref name="path"/>, through a rename, so a run that reads it
    /// never finds half of one.</summary>
    /// <returns>Null, or why it couldn't.</returns>
    private static async Task<string?> TryWriteRecordAsync(string path, ProtectRecord record)
    {
        var next = path + ".new";
        try
        {
            await File.WriteAllBytesAsync(next, record.Format(), CancellationToken.None);
            File.Move(next, path, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>Looks at <paramref name="table"/> for paths whose mounts are lost and takes each as lost
    /// (<see cref="ProtectMountCheck.MarkLost"/>), unless the target is gone.</summary>
    /// <param name="check">The check.</param>
    /// <param name="table">The target's mountinfo, as read.</param>
    /// <param name="first">Whether this is the first look, after which the paths start.sh left unprotected are
    /// logged.</param>
    /// <param name="previous">At the first look of a restart, the record the run before left, or null where it
    /// couldn't be read; otherwise null.</param>
    /// <param name="restart">Whether this run is a restart, whose first look takes the paths lost meanwhile as lost
    /// (<see cref="ProtectMountCheck.TakeLostSince"/>).</param>
    /// <param name="lostNow">Given each path whose mount was lost, by this look or one whose record wasn't written.
    /// </param>
    /// <param name="unpublished">Given each path made read-only whose protection that took away, with how, to publish
    /// once the record is written.</param>
    /// <returns>Whether a mount is lost and the target is gone, which took its mounts with it: nothing is lost, and
    /// nothing is taken as lost.</returns>
    private bool TakeLost(
        ProtectMountCheck check,
        ReadOnlySpan<byte> table,
        bool first,
        ProtectRecord? previous,
        bool restart,
        HashSet<string> lostNow,
        List<(string Path, ProtectLoss Reason)> unpublished)
    {
        var lost = check.FindLost(table);
        if (lost is not null && target.IsGone())
            return true;
        if (first && check.Unprotected is { } atStart)
        {
            for (var i = 0; i < atStart.Count; i++)
                LogUnprotected(logger, atStart[i].Path!, DescribeAtStart(check.States[i]));
        }
        if (first && restart)
        {
            foreach (var (path, reason, protectedNow) in check.TakeLostSince(previous, unpublished))
                LogLostBetweenRuns(logger, path, DescribeBetweenRuns(reason, protectedNow));
        }
        while (lost is not null)
        {
            var state = check.MarkLost(lost, unpublished);
            lostNow.Add(lost);
            LogLost(logger, lost, Describe(state));
            lost = check.FindLost(table);
        }
        return false;
    }

    /// <summary>Words what's at a path that lost its mount, to follow it in a log line.</summary>
    private static string Describe(ProtectableState state) => state switch
    {
        ProtectableState.Protectable => "something start.sh protects is there",
        ProtectableState.Refused => "what's there now is something pen-mount won't protect, so it's left " +
            "unprotected until it isn't",
        _ => "nothing is there now, so it's protected again once it's back",
    };

    /// <summary>Words what's at a path no mount protected at a run's first look, to follow it in a log line.</summary>
    private static string DescribeAtStart(ProtectableState state) => state switch
    {
        ProtectableState.Protectable => "pen-mount protects what's there, but start.sh left it unprotected " +
            "(pen-mount was stopped, or left its mount there writable); pen-proxy fails to have it protected",
        ProtectableState.Refused => "what's there now is something pen-mount won't protect (a symlink there or on " +
            "the way, or not a directory or regular file as it must be)",
        _ => "nothing is there; pen-proxy fails to have it protected once it's back",
    };

    /// <summary>Words how a path lost its mount while no run watched it, to follow it in a log line.</summary>
    private static string DescribeBetweenRuns(ProtectLoss reason, bool protectedNow)
    {
        if (reason is ProtectLoss.Unverified)
        {
            return "start.sh's mount there may not be the one that protected it before, which this kernel can't " +
                "tell, so it's taken as possibly lost";
        }
        if (protectedNow)
            return "start.sh protected it again";
        return reason switch
        {
            ProtectLoss.Removed => Describe(ProtectableState.Absent),
            ProtectLoss.Unprotectable => Describe(ProtectableState.Refused),
            _ => Describe(ProtectableState.Protectable),
        };
    }

    /// <summary>Lists the paths no mount protects for the readiness detail, marking those pen-mount would refuse; or
    /// gives null for none.</summary>
    private static string? DescribeUnprotected(ProtectMountCheck check)
    {
        if (check.Unprotected is not { Count: > 0 } unprotected)
            return null;
        var states = check.States;
        var listed = new string[unprotected.Count];
        for (var i = 0; i < unprotected.Count; i++)
        {
            listed[i] = states[i] is ProtectableState.Refused
                ? $"{unprotected[i].Path} (not something pen-mount protects)"
                : unprotected[i].Path!;
        }
        return $"not protected: {string.Join(", ", listed)}";
    }

    [LoggerMessage(EventId = 110, Level = LogLevel.Warning, Message = "not protecting {Path}: {What}")]
    private static partial void LogUnprotected(ILogger logger, string path, string what);

    [LoggerMessage(EventId = 111, Level = LogLevel.Error,
        Message = "lost the mount protecting {Path} while its target runs: {Now}")]
    private static partial void LogLost(ILogger logger, string path, string now);

    [LoggerMessage(EventId = 112, Level = LogLevel.Warning,
        Message = "{Path} is there again; pen-proxy fails to have it protected")]
    private static partial void LogProtectable(ILogger logger, string path);

    [LoggerMessage(EventId = 113, Level = LogLevel.Warning,
        Message = "can't read the mounts of the target its paths are protected in: {Reason}")]
    private static partial void LogMountsUnreadable(ILogger logger, string reason);

    [LoggerMessage(EventId = 114, Level = LogLevel.Warning,
        Message = "not protecting {Path}: what's there now is something pen-mount won't protect (a symlink there or " +
            "on the way, or not a directory or regular file as it must be)")]
    private static partial void LogRefused(ILogger logger, string path);

    [LoggerMessage(EventId = 115, Level = LogLevel.Error,
        Message = "lost the mount protecting {Path} while no run of pen-proxy watched it: {Now}")]
    private static partial void LogLostBetweenRuns(ILogger logger, string path, string now);

    [LoggerMessage(EventId = 116, Level = LogLevel.Warning,
        Message = "can't read the record of protect's mounts the last run of pen-proxy left at {Path}, so each " +
            "path is taken as protected by a mount that may not be the one there now: {Reason}")]
    private static partial void LogRecordUnreadable(ILogger logger, string path, string reason);

    [LoggerMessage(EventId = 117, Level = LogLevel.Error,
        Message = "can't write the record of protect's mounts at {Path}; it's not ready, and tries again at each " +
            "look: {Reason}")]
    private static partial void LogRecordUnwritable(ILogger logger, string path, string reason);
}
