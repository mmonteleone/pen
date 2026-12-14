using Microsoft.Extensions.Hosting;
using Pen.Proxy.Health;

namespace Pen.Proxy.Hosting;

/// <summary>A feature's long-running part, which serves until the host stops it.</summary>
/// <remarks>
/// Ending on its own, normally or by failing, is a failure: the component turns unhealthy and the host stops, so
/// pen-proxy exits non-zero. Ending after the host asked it to stop is a drain.
/// </remarks>
/// <param name="component">The readiness component it reports, one its feature declares.</param>
/// <param name="readiness">Where it reports.</param>
internal abstract class ProxyService(string component, Readiness readiness) : BackgroundService
{
    /// <summary>Gets the readiness component this service reports.</summary>
    protected string Component { get; } = component;

    /// <summary>Gets where this service reports its readiness.</summary>
    protected Readiness Readiness { get; } = readiness;

    /// <summary>Serves until <paramref name="stoppingToken"/> is cancelled, then drains and returns.</summary>
    /// <param name="stoppingToken">Cancelled when the host stops.</param>
    /// <returns>A task that ends once the service has drained.</returns>
    protected abstract Task ServeAsync(CancellationToken stoppingToken);

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await ServeAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            var detail = ex is ServiceEndedException ended ? ended.Detail : "failed";
            Readiness.Report(Component, HealthState.Unhealthy, detail);
            throw;
        }

        if (stoppingToken.IsCancellationRequested)
            return;
        Readiness.Report(Component, HealthState.Unhealthy, "stopped on its own");
        throw new InvalidOperationException($"{Component} stopped on its own");
    }
}
