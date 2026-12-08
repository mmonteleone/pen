using System.Diagnostics.Metrics;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Events;
using Pen.Shared.Control;

namespace Pen.Proxy.Benchmarks;

/// <summary>Publishing one event to subscribers whose buffers are full, the publisher's steady state when a
/// subscriber falls behind.</summary>
[MemoryDiagnoser]
public class EventPublisherBenchmarks
{
    private sealed record Sample(int Value) : ProxyEvent;

    private readonly Sample _event = new(1);
    private ServiceProvider? _services;
    private EventPublisher? _publisher;
    private List<EventSubscription> _subscriptions = [];

    /// <summary>Gets or sets how many subscribers each event goes to.</summary>
    [Params(1, 4)]
    public int Subscribers { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var options = Options.Create(new ProxyOptions { Events = new EventOptions { SubscriberCapacity = 1024 } });
        _publisher = new EventPublisher(options, new ProxyMetrics(_services.GetRequiredService<IMeterFactory>()));
        _subscriptions = [];
        for (var i = 0; i < Subscribers; i++)
            _subscriptions.Add(_publisher.Subscribe());
        for (var i = 0; i < 2048; i++)
            _publisher.Publish(_event);
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        foreach (var subscription in _subscriptions)
            subscription.Dispose();
        _services?.Dispose();
    }

    [Benchmark]
    public void Publish() => _publisher?.Publish(_event);
}
