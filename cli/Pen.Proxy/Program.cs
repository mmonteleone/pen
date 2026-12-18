using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Configuration;
using Pen.Proxy.Control;
using Pen.Proxy.GitFilter;
using Pen.Proxy.GitFilter.Fuse;
using Pen.Proxy.Hosting;
using Pen.Proxy.Platform;
using Pen.Proxy.Protection;
using Pen.Shared.Control;

namespace Pen.Proxy;

/// <summary>pen-proxy's entry point: the server; with <c>control</c>, the bridge to its control socket; or with
/// <c>check</c>, the check start.sh runs before it mounts anything.</summary>
/// <remarks>Program owns the process's console, environment and clock, and passes them to everything else.</remarks>
internal static partial class Program
{
    private const int UsageExitCode = 2;

    /// <summary>Runs the server, <c>pen-proxy control</c> or <c>pen-proxy check</c>.</summary>
    /// <param name="args">None for the server, <c>control</c> or <c>check</c>.</param>
    /// <returns>The exit code: 1 when proxy.json or what start.sh handed over is invalid, 2 for a usage error, 0
    /// when <c>check</c> finds nothing wrong, and otherwise the server's (<see cref="RunHostAsync"/>) or the bridge's
    /// (<see cref="ControlBridge.RunAsync"/>).</returns>
    public static async Task<int> Main(string[] args) =>
        args switch
        {
            [] => await RunServerAsync(),
            ["control"] => await RunControlAsync(),
            ["check"] => await RunCheckAsync(),
            _ => await WriteUsageAsync(),
        };

    private static async Task<int> RunServerAsync()
    {
        if (MakeNonDumpable() is { } failure)
        {
            ReportStartupFailure(failure);
            return 1;
        }
        if (RaiseOpenFileLimit(out var descriptorLimit) is { } raiseFailure)
        {
            ReportStartupFailure(raiseFailure);
            return 1;
        }
        if (DisableTransparentHugePages() is { } hugePagesFailure)
            ReportHugePagesNotDisabled(hugePagesFailure);

        var configPath = ResolveConfigPath();
        FuseMounts? mounts = null;
        try
        {
            HostApplicationBuilder builder;
            PinnedRoots pins;
            try
            {
                var options = await ProxyOptionsLoader.LoadAsync(
                    configPath, TimeProvider.System, CancellationToken.None);
                if (descriptorLimit is { } limit)
                    DescriptorBudget.Check(configPath, options, limit);
                var target = GitFilterHandoff.ReadTarget(options, ReadVariable(GitFilterHandoff.TargetVariable));
                var descriptors = GitFilterHandoff.ReadDescriptors(
                    options, ReadVariable(GitFilterHandoff.DescriptorsVariable));
                pins = GitFilterHandoff.ReadPins(
                    options, descriptors, ReadVariable(GitFilterHandoff.RootIdsVariable));
                mounts = OpenMounts(options, descriptors);
                builder = ProxyHost.CreateBuilder(configPath, options, ProxyFeatures.All, TimeProvider.System);
                if (target is { } pid)
                {
                    // Each its own: a target's table is valid only until its next read.
                    if (options.Features.Contains(GitFilterFeature.FeatureName))
                        builder.Services.AddSingleton<IMountTarget>(new ProcessMountTarget(pid));
                    if (ProtectWatch.IsEnabled(options))
                        builder.Services.AddSingleton<IProtectTarget>(new ProcessMountTarget(pid));
                }
            }
            catch (ProxyConfigurationException ex)
            {
                ReportStartupFailure(ex.Message);
                return 1;
            }

            builder.Services.AddSingleton(mounts);
            builder.Services.AddSingleton(pins);
            using var host = builder.Build();
            return await RunHostAsync(host);
        }
        finally
        {
            // After the host, whose git filter serves them until it stops.
            mounts?.Dispose();
        }
    }

    /// <summary>Checks, before start.sh mounts anything, what the server would check at start: proxy.json, and that
    /// the settings' descriptors fit under the limit the server will raise its own to; then gives start.sh the mount
    /// targets on standard output, a line each: the paths it protects, then each export's root
    /// (<see cref="MountTargets.Format"/>).</summary>
    /// <remarks>Whether each root is a directory pen-mount can mount over is pen-mount's to tell, as it mounts.
    /// </remarks>
    /// <remarks>start.sh runs it as the server's user, with every privilege dropped, so nothing is mounted for a
    /// server that won't start, and nothing but proxy.json's protected paths and exports.</remarks>
    /// <returns>0, or 1 when something's wrong, which it logs as the server would.</returns>
    private static async Task<int> RunCheckAsync()
    {
        if (MakeNonDumpable() is { } failure)
        {
            ReportStartupFailure(failure);
            return 1;
        }

        var configPath = ResolveConfigPath();
        try
        {
            var options = await ProxyOptionsLoader.LoadAsync(configPath, TimeProvider.System, CancellationToken.None);
            _ = ProxyHost.SelectFeatures(configPath, options.Features, ProxyFeatures.All);
            if (OperatingSystem.IsLinux())
                DescriptorBudget.Check(configPath, options, ReadHardOpenFileLimit());
            await Console.Out.WriteAsync(MountTargets.Format(options));
            await Console.Out.FlushAsync();
            return 0;
        }
        catch (ProxyConfigurationException ex)
        {
            ReportStartupFailure(ex.Message);
            return 1;
        }
    }

    private static string ResolveConfigPath() =>
        Path.GetFullPath(
            ProxyOptionsLoader.ResolvePath(Environment.GetEnvironmentVariable(ProxyOptionsLoader.PathVariable)));

    /// <summary>Reads an environment variable start.sh sets.</summary>
    /// <returns>Its value, or null when it's unset or empty.</returns>
    private static string? ReadVariable(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    /// <summary>Opens the FUSE connections start.sh mounted the git filter's exports with, when it runs.</summary>
    /// <param name="options">The options loaded from proxy.json.</param>
    /// <param name="fds">The descriptors <see cref="GitFilterHandoff.ReadDescriptors"/> read.</param>
    /// <returns>The connections, each over its export, and the exports start.sh didn't mount; or none without the
    /// git filter.</returns>
    /// <remarks>The connections share one pool of buffers, the process's, so their memory doesn't grow with the
    /// exports.</remarks>
    /// <exception cref="ProxyConfigurationException">One isn't /dev/fuse.</exception>
    [SuppressMessage("Reliability", "CA2000", Justification = "The mounts own the channels, and the caller them")]
    private static FuseMounts OpenMounts(ProxyOptions options, IReadOnlyList<int?> fds)
    {
        List<FuseMount> mounts = [];
        List<string> unmounted = [];
        var buffers = new FuseBufferPool(options.GitFilter);
        try
        {
            for (var i = 0; i < fds.Count; i++)
            {
                var root = options.GitFilter.Exports[i].Root!;
                if (fds[i] is not { } fd)
                {
                    unmounted.Add(root);
                    continue;
                }
                try
                {
                    mounts.Add(new FuseMount(root, FuseDeviceChannel.Open(fd, buffers)));
                }
                catch (IOException ex)
                {
                    throw new ProxyConfigurationException($"can't serve the git filter at {root}: {ex.Message}", ex);
                }
            }
        }
        catch
        {
            new FuseMounts(mounts).Dispose();
            throw;
        }
        return new FuseMounts(mounts, unmounted);
    }

    /// <summary>Runs <paramref name="host"/> until it stops.</summary>
    /// <returns>0 after a requested stop, unless the target of the git filter or of the watch on protect's mounts
    /// still runs; 1 when a service failed or stopped on its own, or after a requested stop while the target runs, as
    /// only something in the sandbox can ask for one then, so Docker starts pen-proxy again; and
    /// <see cref="ProxyExitCodes.Remount"/> when the git filter ended to have its exports mounted again
    /// (<see cref="ProxyExitCodes"/>).</returns>
    /// <remarks>A session's pen removes the agent's container before the proxy's, and pen-proxy can't outlive the
    /// target, whose PID namespace it shares, so at a session's end nothing asks a proxy whose target runs to stop.
    /// </remarks>
    internal static async Task<int> RunHostAsync(IHost host)
    {
        // Taken now: running the host disposes it. Either is the agent's init, which start.sh mounted in.
        var target = host.Services.GetService<IMountTarget>() ?? host.Services.GetService<IProtectTarget>();
        try
        {
            // The host stops on SIGTERM or SIGINT, giving services the configured deadline to drain.
            await host.RunAsync();
        }
        catch (Exception ex)
        {
            // The host has already logged the failure, as JSON; rethrowing would add a plain-text trace and abort.
            return ExitCodeOf(ex);
        }
        if (target is null || target.IsGone())
            return ProxyExitCodes.Stopped;
        // The host's own logger has gone with it.
        using (var factory = LoggerFactory.Create(ProxyLogging.Configure))
            LogStoppedWhileTargetRuns(factory.CreateLogger("Pen.Proxy"));
        return ProxyExitCodes.Failed;
    }

    /// <summary>Gives the status a failed host exits with: <see cref="ProxyExitCodes.Remount"/> when every failure
    /// was a service that ended to have the exports mounted again, <see cref="ProxyExitCodes.Reprotect"/> when each
    /// was that or one that ended to have a path protected again, otherwise <see cref="ProxyExitCodes.Failed"/>.
    /// </summary>
    /// <remarks>Both at once is a <see cref="ProxyExitCodes.Reprotect"/>, which pen counts sooner.</remarks>
    internal static int ExitCodeOf(Exception exception) => exception switch
    {
        ServiceEndedException ended => ended.ExitCode,
        AggregateException { InnerExceptions.Count: > 0 } aggregate =>
            aggregate.InnerExceptions.Select(ExitCodeOf).ToList() switch
            {
                var codes when codes.All(code => code == ProxyExitCodes.Remount) => ProxyExitCodes.Remount,
                var codes when codes.All(code => code is ProxyExitCodes.Remount or ProxyExitCodes.Reprotect) =>
                    ProxyExitCodes.Reprotect,
                _ => ProxyExitCodes.Failed,
            },
        _ => ProxyExitCodes.Failed,
    };

    private static async Task<int> RunControlAsync()
    {
        // The bridge holds a connection to the control socket and runs in the container, as the server's user.
        if (MakeNonDumpable() is { } failure)
        {
            await Console.Error.WriteLineAsync($"pen-proxy: {failure}");
            return 1;
        }

        await using var input = Console.OpenStandardInput();
        // Not the console's stream, which ignores EPIPE: the bridge ends when stdout's reader goes away.
        using var stdout = new SafeFileHandle(1, ownsHandle: false);
        await using var output = ControlBridge.OpenOutput(stdout);
        return await BridgeAsync(input, output, Console.Error, CancellationToken.None);
    }

    /// <summary>Bridges <paramref name="input"/> and <paramref name="output"/> to the control socket at
    /// <see cref="ControlOptions.DefaultSocketPath"/>, as <c>pen-proxy control</c>.</summary>
    /// <remarks>The bridge reads no proxy.json: pen runs it while it may be replacing that file, and it needs only
    /// the socket's path, which a session's proxy always has at its default.</remarks>
    /// <returns>The bridge's exit code (<see cref="ControlBridge.RunAsync"/>).</returns>
    internal static Task<int> BridgeAsync(
        Stream input, Stream output, TextWriter error, CancellationToken cancellationToken) =>
        new ControlBridge(ControlOptions.DefaultSocketPath).RunAsync(input, output, error, cancellationToken);

    /// <summary>Marks the process non-dumpable, first thing in either mode, as a backstop.</summary>
    /// <remarks>The agent shares the proxy container's PID namespace and may share its user ID. Non-dumpable, it
    /// can't trace pen-proxy or open its <c>/proc/&lt;pid&gt;</c> <c>root</c> (and so the control socket),
    /// <c>mem</c> or <c>environ</c>. This call can't be what ensures that: a descriptor the agent opened between
    /// execve and here would stay usable. The image does, by making pen-proxy mode 0111 in a container without
    /// CAP_DAC_OVERRIDE or CAP_DAC_READ_SEARCH, so Linux marks it non-dumpable at execve; if that setup slips, this
    /// still shuts the door from here on. The server's <c>status</c> reports the flag. pen-proxy runs on Linux; its
    /// tests also run on macOS, which has no such setting.</remarks>
    /// <returns>Null, or why it couldn't.</returns>
    private static string? MakeNonDumpable()
    {
        if (!OperatingSystem.IsLinux())
            return null;
        try
        {
            Native.SetDumpable(false);
            return null;
        }
        catch (IOException ex)
        {
            return $"can't make itself non-dumpable: {ex.Message}";
        }
    }

    /// <summary>Keeps the kernel from backing the server's memory with transparent huge pages.</summary>
    /// <remarks>The git filter's FUSE buffers are sized for the largest request and kept once allocated, and most of
    /// each is never touched. Where THP is <c>always</c>, khugepaged collapses each 2 MiB range of memory like that
    /// into a huge page in the minutes after start, so the resident set grows towards everything allocated rather
    /// than what's used. Without THP the kernel backs only the pages that are touched. It's an optimization, so a
    /// failure doesn't stop the server. pen-proxy runs on Linux; its tests also run on macOS, which has no such
    /// setting.</remarks>
    /// <returns>Null, or why it couldn't.</returns>
    private static string? DisableTransparentHugePages()
    {
        if (!OperatingSystem.IsLinux())
            return null;
        try
        {
            Native.SetTransparentHugePagesDisabled(true);
            return null;
        }
        catch (IOException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Raises the soft limit on open descriptors to the hard limit, which container runtimes often set far
    /// higher (containerd's soft limit is 1024).</summary>
    /// <remarks>The git filter holds a host descriptor for each file the agent has open to read, up to
    /// <see cref="GitFilterOptions.MaxOpenFiles"/> an export, besides the egress proxy's connections. pen-proxy runs
    /// on Linux; its tests also run on macOS, where nothing is changed.</remarks>
    /// <param name="limit">The soft limit in force afterwards, which <see cref="DescriptorBudget"/> checks the
    /// settings against; null on macOS.</param>
    /// <returns>Null, or why it couldn't.</returns>
    private static string? RaiseOpenFileLimit(out ulong? limit)
    {
        limit = null;
        if (!OperatingSystem.IsLinux())
            return null;
        try
        {
            limit = Native.RaiseOpenFileLimit();
            return null;
        }
        catch (IOException ex)
        {
            return $"can't raise its descriptor limit: {ex.Message}";
        }
    }

    /// <summary>Reads the hard limit on open descriptors, which the server raises its soft limit to.</summary>
    /// <exception cref="ProxyConfigurationException">getrlimit failed.</exception>
    private static ulong ReadHardOpenFileLimit()
    {
        try
        {
            return Native.OpenFileLimits().Hard;
        }
        catch (IOException ex)
        {
            throw new ProxyConfigurationException($"can't read its descriptor limit: {ex.Message}", ex);
        }
    }

    private static async Task<int> WriteUsageAsync()
    {
        await Console.Error.WriteLineAsync("usage: pen-proxy [control | check]");
        return UsageExitCode;
    }

    /// <summary>Logs why the server couldn't start, as JSON like every other log line.</summary>
    private static void ReportStartupFailure(string message)
    {
        // Disposing the factory flushes the console logger's queue before the process exits.
        using var factory = LoggerFactory.Create(ProxyLogging.Configure);
        LogStartupFailed(factory.CreateLogger("Pen.Proxy"), message);
    }

    /// <summary>Logs, as JSON like every other log line, that the server runs with transparent huge pages.</summary>
    private static void ReportHugePagesNotDisabled(string reason)
    {
        using var factory = LoggerFactory.Create(ProxyLogging.Configure);
        LogHugePagesNotDisabled(factory.CreateLogger("Pen.Proxy"), reason);
    }

    [LoggerMessage(EventId = 6, Level = LogLevel.Warning,
        Message = "pen-proxy can't turn off transparent huge pages for itself, so its memory may grow where the " +
            "kernel collapses its buffers into them: {Reason}")]
    private static partial void LogHugePagesNotDisabled(ILogger logger, string reason);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning,
        Message = "pen-proxy was asked to stop while its target, the agent's init, runs; it exits with status 1, " +
            "so Docker starts it again")]
    private static partial void LogStoppedWhileTargetRuns(ILogger logger);

    [LoggerMessage(EventId = 4, Level = LogLevel.Critical, Message = "pen-proxy can't start: {Reason}")]
    private static partial void LogStartupFailed(ILogger logger, string reason);
}
