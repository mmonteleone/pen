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
/// export lost: pen-proxy reports it and fails, and Docker restarts it, and start.sh mounts every export again, over a
/// fresh read-only mount where the old one is gone. Until then the watcher is down with the rest of pen-proxy; the
/// restarted one scans the whole tree before it reports ready. A rename on the host detaches nothing: it carries the
/// agent's mounts along to the new path, so the connection doesn't end, and the old path is covered only by the
/// watcher until pen-proxy restarts for another reason.
/// </para>
/// <para>
/// An export start.sh didn't mount, as no directory was at its root, is left to the watcher like the rest of the
/// tree. Once a directory is there again pen-proxy fails, so start.sh mounts the filter over it. A connection that
/// fails stops the others and fails the service, and so the process, which Docker restarts.
/// </para>
/// </remarks>
internal sealed partial class GitFilterService(
    FuseMounts mounts,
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
            LogNotMounted(logger, root);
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

    /// <summary>Runs every server until one ends or an unmounted export can be mounted, then stops the rest.
    /// </summary>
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
        if (await Task.WhenAny(initialized, ended, mountable) == initialized)
        {
            var detail = mounts.Unmounted.Count == 0 ? null : $"not mounted: {string.Join(", ", mounts.Unmounted)}";
            Readiness.Report(Component, HealthState.Ready, detail);
        }
        var first = await Task.WhenAny(ended, mountable);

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
                $"to mount {root}", $"{root} is a directory again, which start.sh mounts the git filter over");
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
            "removed or recreated); start.sh mounts it again");
    }

    /// <summary>Looks at the root of each export start.sh didn't mount, every
    /// <see cref="GitFilterOptions.UnmountedPollInterval"/>, until one can be mounted.</summary>
    /// <returns>The first root that can be, or null once <paramref name="stoppingToken"/> is cancelled.</returns>
    private async Task<string?> WaitUntilMountableAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (mounts.Unmounted.Count == 0)
                await Task.Delay(Timeout.InfiniteTimeSpan, time, stoppingToken);
            while (true)
            {
                await Task.Delay(options.Value.GitFilter.UnmountedPollInterval, time, stoppingToken);
                foreach (var root in mounts.Unmounted)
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

    /// <summary>Opens the export at <paramref name="root"/> with the rules proxy.json gives it.</summary>
    private ExportFileSystem Open(string root, GitFilterOptions gitFilter)
    {
        var kind = gitFilter.Exports.Single(export => export.Root == root).Kind;
        var policy = kind is GitFilterExportKind.WorkingTree ? Policy.ForWorkingTree() : Policy.ForGitDir(files, root);
        return new ExportFileSystem(root, policy, gitFilter, time, files, events);
    }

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

    [LoggerMessage(EventId = 93, Level = LogLevel.Error,
        Message = "lost the git filter's mount at {Root} while its target runs; pen-proxy fails to have it remounted")]
    private static partial void LogExportLost(ILogger logger, string root);

    [LoggerMessage(EventId = 94, Level = LogLevel.Warning,
        Message = "{Root} is a directory again; pen-proxy fails to have the git filter mounted there")]
    private static partial void LogMountable(ILogger logger, string root);
}
