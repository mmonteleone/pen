using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Events;
using Pen.Shared.Control;
using Pen.Shared.Egress;

namespace Pen.Proxy.Egress;

/// <summary>Holds the egress policy in force and its revision, starting with proxy.json's.</summary>
/// <remarks>
/// The policy and its revision are one immutable snapshot, replaced whole: readers take <see cref="Current"/> once
/// per decision and never lock. Replacements are serialized, so each is checked against the one before it and
/// <see cref="PolicyApplied"/> events go out in revision order.
/// </remarks>
internal sealed class PolicyHolder
{
    private readonly EventPublisher _events;
    private readonly ProxyMetrics _metrics;
    private readonly Lock _replacing = new();
    private PolicySnapshot _current;

    /// <summary>Starts with the policy in proxy.json.</summary>
    /// <param name="options">The options, whose policy <c>ProxyOptionsLoader</c> has checked.</param>
    /// <param name="events">Where a replacement is announced.</param>
    /// <param name="metrics">The counter a replacement adds to.</param>
    public PolicyHolder(IOptions<ProxyOptions> options, EventPublisher events, ProxyMetrics metrics)
    {
        _events = events;
        _metrics = metrics;
        var policy = options.Value.Policy;
        _current = new(policy.CreatePolicy(), policy.Revision);
    }

    /// <summary>Gets the policy in force, with its revision.</summary>
    public PolicySnapshot Current => Volatile.Read(ref _current);

    /// <summary>Puts <paramref name="policy"/> in force if <paramref name="revision"/> is newer than the current
    /// one's, and announces it.</summary>
    /// <returns>The snapshot in force afterwards: the new one, or when <paramref name="revision"/> isn't newer, the
    /// one left in force.</returns>
    public PolicySnapshot TryReplace(EgressPolicy policy, long revision)
    {
        lock (_replacing)
        {
            var current = _current;
            if (revision <= current.Revision)
                return current;
            var replacement = new PolicySnapshot(policy, revision);
            Volatile.Write(ref _current, replacement);
            _metrics.PolicyUpdates.Add(1);
            _events.Publish(new PolicyApplied(revision));
            return replacement;
        }
    }
}

/// <summary>An egress policy with its revision.</summary>
/// <param name="Policy">The policy.</param>
/// <param name="Revision">Its revision.</param>
internal sealed record PolicySnapshot(EgressPolicy Policy, long Revision);
