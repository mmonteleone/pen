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
/// A connection that ends (the device reads ENODEV: the target's mount namespace is gone with its processes, or the
/// filter was unmounted) stops pen-proxy cleanly, with exit status 0, so Docker doesn't restart it: there's nothing
/// left to mount into. A connection that fails stops the others and fails the service, and so the process, which
/// Docker restarts, and start.sh mounts again.
/// </para>
/// </remarks>
internal sealed partial class GitFilterService(
    FuseMounts mounts,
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
        if (mounts.Mounts.Count == 0)
            throw new InvalidOperationException("the git filter has no mount to serve");
        MakeNonDumpable();

        var gitFilter = options.Value.GitFilter;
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

    /// <summary>Runs every server until one ends, then stops the rest.</summary>
    private async Task ServeAsync(List<FuseServer> servers, CancellationToken stoppingToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var runs = servers.Select(server => server.RunAsync(stop.Token)).ToList();
        var initialized = Task.WhenAll(servers.Select(server => server.Initialized));
        var ended = Task.WhenAny(runs);
        if (await Task.WhenAny(initialized, ended) == initialized)
            Readiness.Report(Component, HealthState.Ready, null);
        await ended;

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

        // A connection ended: the target is gone, so pen-proxy stops, cleanly, and isn't restarted.
        LogUnmounted(logger);
        Readiness.Report(Component, HealthState.Unhealthy, "unmounted");
        lifetime.StopApplication();
        await Task.Delay(Timeout.InfiniteTimeSpan, time, stoppingToken);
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
        Message = "the git filter's FUSE connection is gone; pen-proxy stops")]
    private static partial void LogUnmounted(ILogger logger);
}
