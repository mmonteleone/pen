using System.Diagnostics.Metrics;

namespace Pen.Proxy.Diagnostics;

/// <summary>pen-proxy's counters, on one meter from the host's meter factory.</summary>
internal sealed class ProxyMetrics : IDisposable
{
    /// <summary>The meter's name, for listeners.</summary>
    public const string MeterName = "Pen.Proxy";

    private readonly Meter _meter;

    /// <summary>Creates the meter and its counters.</summary>
    /// <param name="meterFactory">The host's meter factory, which disposes the meter with the host.</param>
    public ProxyMetrics(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create(MeterName);
        EventsDropped = _meter.CreateCounter<long>(
            "pen_proxy.events.dropped", "{event}", "Events a slow subscriber lost because its buffer was full.");
    }

    /// <summary>Gets the count of events dropped from full subscriber buffers.</summary>
    public Counter<long> EventsDropped { get; }

    /// <summary>Disposes the meter, which the factory would also do; disposing twice is harmless.</summary>
    public void Dispose() => _meter.Dispose();
}
