using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;

namespace Pen.Proxy.Diagnostics;

/// <summary>pen-proxy's counters, on one meter from the host's meter factory, with their totals kept for status.
/// </summary>
internal sealed class ProxyMetrics : IDisposable
{
    /// <summary>The meter's name, for listeners.</summary>
    public const string MeterName = "Pen.Proxy";

    private readonly Meter _meter;
    private readonly MeterListener _listener;

    // Written only while the listener starts or an instrument is published, both under the lock; read by Totals.
    private readonly Lock _gate = new();
    private readonly SortedDictionary<string, StrongBox<long>> _totals = new(StringComparer.Ordinal);

    /// <summary>Creates the meter and its counters, and starts keeping their totals.</summary>
    /// <param name="meterFactory">The host's meter factory, which disposes the meter with the host.</param>
    public ProxyMetrics(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create(MeterName);
        // Each counter's total lives in the box given as its state, so a measurement is one interlocked add: no lookup
        // and no allocation.
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter != _meter || instrument is not (Counter<long> or UpDownCounter<long>))
                    return;
                var total = new StrongBox<long>();
                lock (_gate)
                    _totals[instrument.Name] = total;
                listener.EnableMeasurementEvents(instrument, total);
            },
        };
        _listener.SetMeasurementEventCallback<long>(static (_, measurement, _, state) =>
        {
            if (state is StrongBox<long> total)
                Interlocked.Add(ref total.Value, measurement);
        });
        _listener.Start();

        EventsDropped = _meter.CreateCounter<long>(
            "pen_proxy.events.dropped", "{event}", "Events a slow subscriber lost because its buffer was full.");
        EventLogLost = _meter.CreateCounter<long>(
            "pen_proxy.events.log_lost", "{event}", "Events the event log couldn't write to its files.");
        EventSubscribers = _meter.CreateUpDownCounter<long>(
            "pen_proxy.events.subscribers", "{subscriber}", "Subscribers to the proxy's events.");
        ControlConnections = _meter.CreateCounter<long>(
            "pen_proxy.control.connections", "{connection}", "Connections the control channel accepted.");
        PolicyUpdates = _meter.CreateCounter<long>(
            "pen_proxy.policy.updates", "{update}", "Egress policies the control channel applied.");
        EgressConnections = _meter.CreateCounter<long>(
            "pen_proxy.egress.connections", "{connection}", "Connections the egress proxy served.");
        EgressBusy = _meter.CreateCounter<long>(
            "pen_proxy.egress.busy", "{connection}", "Connections the egress proxy refused for being at its limit.");
        EgressAllowed = _meter.CreateCounter<long>(
            "pen_proxy.egress.allowed", "{request}", "Requests the egress proxy allowed and connected.");
        EgressRefused = _meter.CreateCounter<long>(
            "pen_proxy.egress.refused", "{request}", "Requests the egress policy refused.");
        EgressUnreachable = _meter.CreateCounter<long>(
            "pen_proxy.egress.unreachable", "{request}", "Allowed requests whose destination couldn't be reached.");
        EgressHeld = _meter.CreateCounter<long>(
            "pen_proxy.egress.held", "{request}", "Requests the egress proxy held for an answer.");
        EgressHoldLimited = _meter.CreateCounter<long>(
            "pen_proxy.egress.hold_limited", "{request}",
            "Requests refused at once because holding them would pass a limit on held requests or asks.");
    }

    /// <summary>Gets the count of events dropped from full subscriber buffers.</summary>
    public Counter<long> EventsDropped { get; }

    /// <summary>Gets the count of events the event log couldn't write to its files.</summary>
    public Counter<long> EventLogLost { get; }

    /// <summary>Gets the count of current event subscribers.</summary>
    public UpDownCounter<long> EventSubscribers { get; }

    /// <summary>Gets the count of connections the control channel accepted.</summary>
    public Counter<long> ControlConnections { get; }

    /// <summary>Gets the count of egress policies applied after the one pen-proxy started with.</summary>
    public Counter<long> PolicyUpdates { get; }

    /// <summary>Gets the count of connections the egress proxy served, not counting those refused for its limit.
    /// </summary>
    public Counter<long> EgressConnections { get; }

    /// <summary>Gets the count of connections the egress proxy refused for being at its limit.</summary>
    public Counter<long> EgressBusy { get; }

    /// <summary>Gets the count of requests the egress proxy allowed and connected.</summary>
    public Counter<long> EgressAllowed { get; }

    /// <summary>Gets the count of requests the egress policy refused.</summary>
    public Counter<long> EgressRefused { get; }

    /// <summary>Gets the count of allowed requests whose destination couldn't be reached.</summary>
    public Counter<long> EgressUnreachable { get; }

    /// <summary>Gets the count of requests the egress proxy held for an answer.</summary>
    public Counter<long> EgressHeld { get; }

    /// <summary>Gets the count of requests refused at once because holding them would pass a hold limit.</summary>
    public Counter<long> EgressHoldLimited { get; }

    /// <summary>Reads each counter's total since the server started (for an up-down counter, its value).</summary>
    /// <returns>The totals, by counter name.</returns>
    public IReadOnlyDictionary<string, long> ReadTotals()
    {
        var totals = new SortedDictionary<string, long>(StringComparer.Ordinal);
        lock (_gate)
        {
            foreach (var (name, total) in _totals)
                totals[name] = Interlocked.Read(ref total.Value);
        }
        return totals;
    }

    /// <summary>Stops keeping totals and disposes the meter, which the factory would also do; disposing twice is
    /// harmless.</summary>
    public void Dispose()
    {
        _listener.Dispose();
        _meter.Dispose();
    }
}
