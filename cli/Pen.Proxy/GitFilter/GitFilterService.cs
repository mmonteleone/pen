using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Events;
using Pen.Proxy.GitFilter.Fuse;
using Pen.Proxy.Health;
using Pen.Proxy.Hosting;
using Pen.Proxy.Platform;
using Pen.Shared.Control;

namespace Pen.Proxy.GitFilter;

/// <summary>Serves each export over the FUSE connection start.sh mounted it with, and reports ready once every
/// connection is negotiated.</summary>
/// <remarks>
/// <para>
/// The process is made non-dumpable again before anything is served, and serving stops short if it isn't: the agent
/// shares this process's PID namespace and may share its user, and a dumpable server's memory and descriptors would
/// be open to it.
/// </para>
/// <para>
/// A connection ends (the device reads ENODEV) when the last mount of its file system goes. That happens when the
/// target's mount namespace goes with its processes, and then pen-proxy stops cleanly, with exit status 0, so Docker
/// doesn't restart it: there's nothing left to mount into. It also happens while the target runs, when the host
/// removes or recreates the export's root or a directory above it: the kernel detaches the mounts over a directory
/// that's gone, the fail-closed one included, and the agent finds whatever is now at that path. A connection ends
/// only once its mounts are detached and nothing in the agent still holds the directory (a working directory or a
/// descriptor in it). So unless the target is plainly gone (<see cref="IMountTarget"/>), a connection that ends is an
/// export lost: pen-proxy reports it and fails with <see cref="ProxyExitCodes.Remount"/>, and Docker restarts it, and
/// start.sh mounts every export again, over a fresh read-only mount where the old one is gone. Until then the watcher
/// is down with the rest of pen-proxy; the restarted one scans the whole tree before it reports ready. Since a
/// connection doesn't end while the agent holds the directory, and a rename on the host detaches nothing but carries
/// the agent's mounts along to the new path, the git filter also looks at the target's mount table about once a second
/// and fails the same way once the mount on top at an export's root isn't the filter's own. Pen pauses the agent
/// while the git filter isn't ready, and while pen-proxy is down.
/// </para>
/// <para>
/// An export start.sh didn't mount, as no directory was at its root, is left to the watcher like the rest of the
/// tree. Once a directory is there again pen-proxy fails, so start.sh mounts the filter over it. A connection that
/// fails stops the others and fails the service, and so the process, which Docker restarts.
/// </para>
/// <para>
/// A pinned export (a nested clone's <c>.git</c>) is never mounted again over another directory: pen-mount mounts it
/// only over the fail-closed mount the session started with, so one it lost stays unmounted, isn't waited for, and is
/// the watcher's like the rest of the tree, which moves aside whatever <c>.git</c> is there. One that's mounted is
/// served only while its root is the directory pen-mount mounted over (<see cref="PinnedRoots"/>).
/// </para>
/// </remarks>
internal sealed partial class GitFilterService(
    FuseMounts mounts,
    PinnedRoots pins,
    IMountTarget target,
    IOptions<ProxyOptions> options,
    IGitDirFiles files,
    EventPublisher events,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    Readiness readiness,
    ILogger<GitFilterService> logger,
    ILogger<FuseServer> serverLogger)
    : ProxyService(GitFilterFeature.ComponentName, readiness)
{
    protected override async Task ServeAsync(CancellationToken stoppingToken)
    {
        if (mounts.Mounts.Count == 0 && mounts.Unmounted.Count == 0)
            throw new InvalidOperationException("the git filter has no export to serve");
        MakeNonDumpable();

        var gitFilter = options.Value.GitFilter;
        foreach (var root in mounts.Unmounted)
        {
            if (IsPinned(root))
                LogPinnedNotMounted(logger, root);
            else
                LogNotMounted(logger, root);
        }
        List<ExportFileSystem> exports = [];
        try
        {
            List<FuseServer> servers = [];
            foreach (var mount in mounts.Mounts)
            {
                var export = Open(mount.Root, gitFilter);
                exports.Add(export);
                servers.Add(new FuseServer(mount.Channel, export, gitFilter, events, time, serverLogger));
                LogServing(logger, mount.Root);
            }
            await ServeAsync(servers, stoppingToken);
        }
        finally
        {
            foreach (var export in exports)
                export.Dispose();
        }
    }

    /// <summary>Runs every server until one ends, an export's mount is gone from its root in the target, or an
    /// unmounted export can be mounted, then stops the rest.</summary>
    /// <param name="servers">The servers, in the order of <see cref="FuseMounts.Mounts"/>.</param>
    /// <param name="stoppingToken">Cancelled when the host stops.</param>
    private async Task ServeAsync(List<FuseServer> servers, CancellationToken stoppingToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var runs = servers.Select(server => server.RunAsync(stop.Token)).ToList();
        var initialized = Task.WhenAll(servers.Select(server => server.Initialized));
        var mountable = WaitUntilMountableAsync(stop.Token);
        var firstEnded = runs.Count == 0 ? null : Task.WhenAny(runs);
        var ended = firstEnded ?? Task.Delay(Timeout.InfiniteTimeSpan, time, stop.Token);
        var detached = Task.FromResult<string?>(null);
        Task first;
        if (await Task.WhenAny(initialized, ended, mountable) == initialized)
        {
            detached = WatchMountsAsync(stop.Token);
            first = await Task.WhenAny(ended, mountable, detached);
        }
        else
        {
            first = await Task.WhenAny(ended, mountable);
        }

        await stop.CancelAsync();
        var all = Task.WhenAll(runs);
        try
        {
            await all;
        }
        catch (Exception) when (all.Exception is not null)
        {
            // Every server's failure is in all.Exception; the first one ends the service, below.
        }

        if (stoppingToken.IsCancellationRequested)
            return;
        if (all.Exception?.InnerExceptions is [var failure, ..])
            ExceptionDispatchInfo.Throw(failure);

        if (first == mountable && await mountable is { } root)
        {
            LogMountable(logger, root);
            throw new ServiceEndedException(
                $"to mount {root}",
                $"{root} is a directory again, which start.sh mounts the git filter over",
                ProxyExitCodes.Remount);
        }

        if (first == detached && await detached is { } moved)
        {
            LogMountGone(logger, moved);
            throw new ServiceEndedException(
                $"lost {moved}",
                $"the git filter's mount is no longer on top at {moved} in its target (the host removed, replaced " +
                "or renamed it or a directory above it); start.sh mounts it again",
                ProxyExitCodes.Remount);
        }

        var lost = mounts.Mounts[runs.IndexOf(await firstEnded!)].Root;
        if (target.IsGone())
        {
            LogTargetGone(logger, lost);
            Readiness.Report(Component, HealthState.Unhealthy, "unmounted");
            lifetime.StopApplication();
            await Task.Delay(Timeout.InfiniteTimeSpan, time, stoppingToken);
        }
        LogExportLost(logger, lost);
        throw new ServiceEndedException(
            $"lost {lost}",
            $"the git filter's mount at {lost} is gone while its target runs (it or a directory above it was " +
            "removed or recreated); start.sh mounts it again",
            ProxyExitCodes.Remount);
    }

    /// <summary>Looks, every <see cref="GitFilterOptions.ExportCheckInterval"/>, at the mount on top at each
    /// mounted export's root in the target's mount namespace, reporting ready while each is the filter's own: the
    /// one first found there. A host that removes, replaces or renames an export's root, or a directory above it,
    /// takes the agent's mounts there away (or along, for a rename) without ending the connection while anything in
    /// the agent holds the directory, so the connection's end can't be all that tells.</summary>
    /// <returns>The first root whose mount on top isn't the filter's own, while the target lives; or null once
    /// <paramref name="stoppingToken"/> is cancelled.</returns>
    /// <remarks>While the table can't be read and the target lives, the git filter isn't ready, so pen pauses the
    /// agent; a target that's gone takes its connections with it, which ends the service.</remarks>
    private async Task<string?> WatchMountsAsync(CancellationToken stoppingToken)
    {
        var readyDetail = mounts.Unmounted.Count == 0 ? null : $"not mounted: {string.Join(", ", mounts.Unmounted)}";
        Dictionary<string, string> devices = new(StringComparer.Ordinal);
        var unreadable = false;
        try
        {
            while (true)
            {
                string text;
                try
                {
                    text = target.ReadMounts();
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
                    await Task.Delay(options.Value.GitFilter.ExportCheckInterval, time, stoppingToken);
                    continue;
                }

                unreadable = false;
                if (FindMoved(MountTable.Parse(text), devices) is not { } moved)
                    Readiness.Report(Component, HealthState.Ready, readyDetail);
                else if (!target.IsGone())
                    return moved;
                await Task.Delay(options.Value.GitFilter.ExportCheckInterval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Finds a mounted export whose root doesn't have the filter's own mount on top in
    /// <paramref name="table"/>.</summary>
    /// <param name="table">The target's mounts.</param>
    /// <param name="devices">Each root's filter mount's device, as first found; roots found for the first time are
    /// added.</param>
    /// <returns>The root, or null when each has its own.</returns>
    private string? FindMoved(MountTable table, Dictionary<string, string> devices)
    {
        foreach (var mount in mounts.Mounts)
        {
            if (table.TopAt(mount.Root) is not { FileSystemType: MountTable.FilterType } top)
                return mount.Root;
            if (devices.TryGetValue(mount.Root, out var device))
            {
                if (!string.Equals(device, top.Device, StringComparison.Ordinal))
                    return mount.Root;
            }
            else
            {
                devices[mount.Root] = top.Device;
            }
        }
        return null;
    }

    /// <summary>Looks at the root of each export start.sh didn't mount but a pinned one, every
    /// <see cref="GitFilterOptions.ExportCheckInterval"/>, until one can be mounted.</summary>
    /// <returns>The first root that can be, or null once <paramref name="stoppingToken"/> is cancelled.</returns>
    private async Task<string?> WaitUntilMountableAsync(CancellationToken stoppingToken)
    {
        try
        {
            var waiting = mounts.Unmounted.Where(root => !IsPinned(root)).ToList();
            if (waiting.Count == 0)
                await Task.Delay(Timeout.InfiniteTimeSpan, time, stoppingToken);
            while (true)
            {
                await Task.Delay(options.Value.GitFilter.ExportCheckInterval, time, stoppingToken);
                foreach (var root in waiting)
                {
                    if (GitFilterHandoff.IsServable(root))
                        return root;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Opens the export at <paramref name="root"/> with the rules proxy.json gives it, served only while
    /// it's the directory pen-mount mounted over when it's pinned.</summary>
    /// <exception cref="IOException">The export is pinned, and start.sh handed over no pin for it.</exception>
    private ExportFileSystem Open(string root, GitFilterOptions gitFilter)
    {
        var export = gitFilter.Exports.Single(export => export.Root == root);
        var policy = export.Kind is GitFilterExportKind.WorkingTree
            ? Policy.ForWorkingTree()
            : Policy.ForGitDir(files, root, export.Worktrees, export.MainWorktree);
        var pin = export.Pinned
            ? pins.Find(root) ?? throw new IOException($"the pinned export {root} has no pin")
            : (RootPin?)null;
        return new ExportFileSystem(root, policy, gitFilter, time, files, events, pin);
    }

    /// <summary>Tells whether the export at <paramref name="root"/> is pinned.</summary>
    private bool IsPinned(string root) =>
        options.Value.GitFilter.Exports.Any(export => export.Root == root && export.Pinned);

    /// <summary>Marks the process non-dumpable, as <c>Program</c> did at start, and checks it is (Linux only).
    /// </summary>
    /// <exception cref="IOException">It's still dumpable, or prctl failed.</exception>
    private static void MakeNonDumpable()
    {
        if (!OperatingSystem.IsLinux())
            return;
        Native.SetDumpable(false);
        if (Native.IsDumpable())
            throw new IOException("pen-proxy is still dumpable; it won't serve the git filter");
    }

    [LoggerMessage(EventId = 90, Level = LogLevel.Information, Message = "serving {Root} over FUSE")]
    private static partial void LogServing(ILogger logger, string root);

    [LoggerMessage(EventId = 91, Level = LogLevel.Warning,
        Message = "the git filter's FUSE connection at {Root} is gone with its target; pen-proxy stops")]
    private static partial void LogTargetGone(ILogger logger, string root);

    [LoggerMessage(EventId = 92, Level = LogLevel.Warning,
        Message = "not serving {Root}: start.sh found no directory there to mount the git filter over")]
    private static partial void LogNotMounted(ILogger logger, string root);

    [LoggerMessage(EventId = 97, Level = LogLevel.Warning,
        Message = "not serving {Root}: it isn't the directory the session started with (the host removed, replaced " +
            "or moved it), so it's never mounted again; the watcher moves aside what's there")]
    private static partial void LogPinnedNotMounted(ILogger logger, string root);

    [LoggerMessage(EventId = 93, Level = LogLevel.Error,
        Message = "lost the git filter's mount at {Root} while its target runs; pen-proxy fails to have it remounted")]
    private static partial void LogExportLost(ILogger logger, string root);

    [LoggerMessage(EventId = 94, Level = LogLevel.Warning,
        Message = "{Root} is a directory again; pen-proxy fails to have the git filter mounted there")]
    private static partial void LogMountable(ILogger logger, string root);

    [LoggerMessage(EventId = 95, Level = LogLevel.Error,
        Message = "the git filter's mount isn't on top at {Root} in its target; pen-proxy fails to have it remounted")]
    private static partial void LogMountGone(ILogger logger, string root);

    [LoggerMessage(EventId = 96, Level = LogLevel.Error,
        Message = "can't read the mounts of the git filter's target, so the git filter isn't ready: {Reason}")]
    private static partial void LogMountsUnreadable(ILogger logger, string reason);
}
