using System.Collections.Immutable;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Diagnostics;
using Pen.Shared.Control;

namespace Pen.Proxy.Events;

/// <summary>Fans each published event out to every subscriber, without ever waiting on one.</summary>
/// <remarks>
/// Each subscriber has its own bounded buffer that drops its oldest event when full, so a slow subscriber loses
/// events (and counts them) rather than slowing the publisher. Publishing never waits on a reader and allocates
/// nothing; subscribing and unsubscribing never block it either.
/// </remarks>
internal sealed class EventPublisher(IOptions<ProxyOptions> options, ProxyMetrics metrics)
{
    private readonly int _capacity = options.Value.Events.SubscriberCapacity;

    // Replaced whole through ImmutableInterlocked, so Publish reads a stable array without locking.
    private ImmutableArray<EventSubscription> _subscribers = [];

    /// <summary>Adds a subscriber that receives every event published from now until it's disposed.</summary>
    /// <returns>The subscription; the caller disposes it.</returns>
    public EventSubscription Subscribe()
    {
        var subscription = new EventSubscription(this, _capacity, metrics.EventsDropped);
        ImmutableInterlocked.Update(ref _subscribers, static (current, added) => current.Add(added), subscription);
        metrics.EventSubscribers.Add(1);
        return subscription;
    }

    /// <summary>Offers <paramref name="domainEvent"/> to every current subscriber.</summary>
    /// <param name="domainEvent">The event.</param>
    public void Publish(ProxyEvent domainEvent)
    {
        ArgumentNullException.ThrowIfNull(domainEvent);
        // One read: the array a concurrent Subscribe or Remove replaces stays whole.
        var subscribers = _subscribers;
        for (var i = 0; i < subscribers.Length; i++)
            subscribers[i].Offer(domainEvent);
    }

    /// <summary>Stops offering events to <paramref name="subscription"/>.</summary>
    /// <param name="subscription">A subscription this publisher made.</param>
    internal void Remove(EventSubscription subscription)
    {
        if (ImmutableInterlocked.Update(
                ref _subscribers, static (current, removed) => current.Remove(removed), subscription))
        {
            metrics.EventSubscribers.Add(-1);
        }
    }
}
