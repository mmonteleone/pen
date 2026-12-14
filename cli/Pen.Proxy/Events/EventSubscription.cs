using System.Diagnostics.Metrics;
using System.Threading.Channels;
using Pen.Shared.Control;

namespace Pen.Proxy.Events;

/// <summary>One subscriber's bounded buffer of events, which drops its oldest event when full.</summary>
internal sealed class EventSubscription : IDisposable
{
    private readonly EventPublisher _publisher;
    private readonly Counter<long> _droppedCounter;
    private readonly Channel<ProxyEvent> _channel;
    private long _dropped;

    /// <summary>Creates a subscription's buffer; <see cref="EventPublisher.Subscribe"/> is the only caller.</summary>
    /// <param name="publisher">The publisher, which stops offering events when this is disposed.</param>
    /// <param name="capacity">How many events the buffer holds.</param>
    /// <param name="droppedCounter">The counter each dropped event adds to.</param>
    internal EventSubscription(EventPublisher publisher, int capacity, Counter<long> droppedCounter)
    {
        _publisher = publisher;
        _droppedCounter = droppedCounter;
        // Continuations never run on the publisher's thread, so a reader can't hold it up.
        var channelOptions = new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        };
        _channel = Channel.CreateBounded<ProxyEvent>(channelOptions, OnDropped);
    }

    /// <summary>Gets the reader for this subscriber's events, completed when the subscription is disposed.</summary>
    public ChannelReader<ProxyEvent> Reader => _channel.Reader;

    /// <summary>Gets how many events this subscriber lost because its buffer was full.</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Stops receiving events and completes <see cref="Reader"/> once the buffered events are read.</summary>
    public void Dispose()
    {
        _publisher.Remove(this);
        _channel.Writer.TryComplete();
    }

    /// <summary>Buffers <paramref name="domainEvent"/>, dropping the oldest buffered event if full.</summary>
    /// <param name="domainEvent">The event.</param>
    internal void Offer(ProxyEvent domainEvent) => _channel.Writer.TryWrite(domainEvent);

    private void OnDropped(ProxyEvent dropped)
    {
        Interlocked.Increment(ref _dropped);
        _droppedCounter.Add(1);
    }
}
