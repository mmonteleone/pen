using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Events;
using Pen.Shared.Control;

namespace Pen.Proxy.Tests;

public sealed class EventPublisherTests : IDisposable
{
    private sealed record Numbered(int Value) : ProxyEvent;

    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();

    public void Dispose() => _services.Dispose();

    private EventPublisher CreatePublisher(int capacity)
    {
        var options = new ProxyOptions { Events = new EventOptions { SubscriberCapacity = capacity } };
        var metrics = new ProxyMetrics(_services.GetRequiredService<IMeterFactory>());
        return new EventPublisher(Options.Create(options), metrics);
    }

    private static List<int> Drain(EventSubscription subscription)
    {
        var values = new List<int>();
        while (subscription.Reader.TryRead(out var domainEvent))
            values.Add(((Numbered)domainEvent).Value);
        return values;
    }

    [Fact]
    public void EverySubscriberGetsEveryEventInOrder()
    {
        var publisher = CreatePublisher(16);
        using var first = publisher.Subscribe();
        using var second = publisher.Subscribe();

        for (var i = 0; i < 5; i++)
            publisher.Publish(new Numbered(i));

        Assert.Equal([0, 1, 2, 3, 4], Drain(first));
        Assert.Equal([0, 1, 2, 3, 4], Drain(second));
        Assert.Equal(0, first.Dropped);
    }

    [Fact]
    public void AFullBufferDropsItsOldestEventsAndCountsThem()
    {
        var publisher = CreatePublisher(3);
        using var slow = publisher.Subscribe();
        using var fast = publisher.Subscribe();
        var fastSeen = new List<int>();

        for (var i = 0; i < 10; i++)
        {
            publisher.Publish(new Numbered(i));
            fastSeen.AddRange(Drain(fast));
        }

        Assert.Equal([7, 8, 9], Drain(slow));
        Assert.Equal(7, slow.Dropped);
        Assert.Equal([0, 1, 2, 3, 4, 5, 6, 7, 8, 9], fastSeen);
        Assert.Equal(0, fast.Dropped);
    }

    [Fact]
    public void DroppedEventsAddToTheMeter()
    {
        var publisher = CreatePublisher(1);
        using var subscription = publisher.Subscribe();
        long measured = 0;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == ProxyMetrics.MeterName && instrument.Name == "pen_proxy.events.dropped")
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref measured, value));
        listener.Start();

        for (var i = 0; i < 4; i++)
            publisher.Publish(new Numbered(i));

        Assert.Equal(3, subscription.Dropped);
        Assert.Equal(3, Interlocked.Read(ref measured));
    }

    [Fact]
    public async Task ASubscriberThatNeverReadsNeverHoldsUpThePublisher()
    {
        var publisher = CreatePublisher(8);
        using var stuck = publisher.Subscribe();
        using var reader = publisher.Subscribe();
        const int count = 200_000;
        var received = 0;
        var reading = Task.Run(async () =>
        {
            await foreach (var _ in reader.Reader.ReadAllAsync(TestContext.Current.CancellationToken))
                received++;
        }, TestContext.Current.CancellationToken);

        var publishing = Task.Run(() =>
        {
            for (var i = 0; i < count; i++)
                publisher.Publish(new Numbered(i));
        }, TestContext.Current.CancellationToken);

        await publishing.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        reader.Dispose();
        await reading.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(count - 8, stuck.Dropped);
        Assert.Equal(count, received + reader.Dropped);
    }

    [Fact]
    public async Task DisposingCompletesTheReaderAndStopsDelivery()
    {
        var publisher = CreatePublisher(4);
        var subscription = publisher.Subscribe();
        publisher.Publish(new Numbered(1));

        subscription.Dispose();
        publisher.Publish(new Numbered(2));

        Assert.Equal([1], Drain(subscription));
        await subscription.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void PublishingAllocatesNothing()
    {
        var publisher = CreatePublisher(4);
        using var first = publisher.Subscribe();
        using var second = publisher.Subscribe();
        var domainEvent = new Numbered(0);
        // Fill both buffers first, so each publish below drops one event and buffers another.
        for (var i = 0; i < 16; i++)
            publisher.Publish(domainEvent);

        // Any JIT or tier-up work on this thread can allocate once, so a steady state must show zero in some attempt.
        var least = long.MaxValue;
        for (var attempt = 0; attempt < 10 && least != 0; attempt++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
                publisher.Publish(domainEvent);
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, least);
    }
}
