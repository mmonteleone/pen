using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Health;

namespace Pen.Proxy.Hosting;

/// <summary>Logs the host's start and stop, and reports the host's own readiness.</summary>
internal sealed partial class ProxyLifecycle(
    IOptions<ProxyOptions> options, Readiness readiness, ILogger<ProxyLifecycle> logger) : IHostedLifecycleService
{
    /// <summary>The name the host reports its readiness under.</summary>
    public const string ComponentName = "host";

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        readiness.Report(ComponentName, HealthState.Starting, null);
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        var features = options.Value.Features;
        LogStarted(logger, features.Count == 0 ? "none" : string.Join(", ", features));
        readiness.Report(ComponentName, HealthState.Ready, null);
        return Task.CompletedTask;
    }

    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        LogStopping(logger, options.Value.ShutdownTimeout);
        readiness.Report(ComponentName, HealthState.Unhealthy, "stopping");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        LogStopped(logger);
        return Task.CompletedTask;
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "pen-proxy started with features: {Features}")]
    private static partial void LogStarted(ILogger logger, string features);

    [LoggerMessage(
        EventId = 2, Level = LogLevel.Information, Message = "pen-proxy stopping; draining for up to {Timeout}")]
    private static partial void LogStopping(ILogger logger, TimeSpan timeout);

    [LoggerMessage(EventId = 3, Level = LogLevel.Information, Message = "pen-proxy stopped")]
    private static partial void LogStopped(ILogger logger);
}
