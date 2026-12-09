using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Configuration;
using Pen.Proxy.Control;
using Pen.Proxy.Hosting;
using Pen.Proxy.Platform;

namespace Pen.Proxy;

/// <summary>pen-proxy's entry point: the server, or with <c>control</c>, the bridge to its control socket.</summary>
/// <remarks>Program owns the process's console, environment and clock, and passes them to everything else.</remarks>
internal static partial class Program
{
    private const int UsageExitCode = 2;

    /// <summary>Runs the server, or <c>pen-proxy control</c>.</summary>
    /// <param name="args">None for the server, or <c>control</c>.</param>
    /// <returns>The exit code: 1 when the server's proxy.json is invalid, 2 for a usage error, and otherwise the
    /// server's (<see cref="RunHostAsync"/>) or the bridge's (<see cref="ControlBridge.RunAsync"/>).</returns>
    public static async Task<int> Main(string[] args) =>
        args switch
        {
            [] => await RunServerAsync(),
            ["control"] => await RunControlAsync(),
            _ => await WriteUsageAsync(),
        };

    private static async Task<int> RunServerAsync()
    {
        if ((MakeNonDumpable() ?? RaiseOpenFileLimit()) is { } failure)
        {
            ReportStartupFailure(failure);
            return 1;
        }

        var configPath = Path.GetFullPath(
            ProxyOptionsLoader.ResolvePath(Environment.GetEnvironmentVariable(ProxyOptionsLoader.PathVariable)));
        HostApplicationBuilder builder;
        try
        {
            var options = await ProxyOptionsLoader.LoadAsync(configPath, TimeProvider.System, CancellationToken.None);
            builder = ProxyHost.CreateBuilder(configPath, options, ProxyFeatures.All, TimeProvider.System);
        }
        catch (ProxyConfigurationException ex)
        {
            ReportStartupFailure(ex.Message);
            return 1;
        }

        using var host = builder.Build();
        return await RunHostAsync(host);
    }

    /// <summary>Runs <paramref name="host"/> until it stops.</summary>
    /// <returns>0 after a requested stop, or 1 when a service failed or stopped on its own.</returns>
    internal static async Task<int> RunHostAsync(IHost host)
    {
        try
        {
            // The host stops on SIGTERM or SIGINT, giving services the configured deadline to drain.
            await host.RunAsync();
            return 0;
        }
        catch (Exception)
        {
            // The host has already logged the failure, as JSON; rethrowing would add a plain-text trace and abort.
            return 1;
        }
    }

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

    /// <summary>Raises the soft limit on open descriptors to the hard limit, which container runtimes often set far
    /// higher (containerd's soft limit is 1024).</summary>
    /// <remarks>The git filter holds a host descriptor for each file the agent has open to read, up to
    /// <see cref="GitFilterOptions.MaxOpenFiles"/> an export, besides the egress proxy's connections. pen-proxy runs
    /// on Linux; its tests also run on macOS, where nothing is changed.</remarks>
    /// <returns>Null, or why it couldn't.</returns>
    private static string? RaiseOpenFileLimit()
    {
        if (!OperatingSystem.IsLinux())
            return null;
        try
        {
            Native.RaiseOpenFileLimit();
            return null;
        }
        catch (IOException ex)
        {
            return $"can't raise its descriptor limit: {ex.Message}";
        }
    }

    private static async Task<int> WriteUsageAsync()
    {
        await Console.Error.WriteLineAsync("usage: pen-proxy [control]");
        return UsageExitCode;
    }

    /// <summary>Logs why the server couldn't start, as JSON like every other log line.</summary>
    private static void ReportStartupFailure(string message)
    {
        // Disposing the factory flushes the console logger's queue before the process exits.
        using var factory = LoggerFactory.Create(ProxyLogging.Configure);
        LogStartupFailed(factory.CreateLogger("Pen.Proxy"), message);
    }

    [LoggerMessage(EventId = 4, Level = LogLevel.Critical, Message = "pen-proxy can't start: {Reason}")]
    private static partial void LogStartupFailed(ILogger logger, string reason);
}
