using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Egress;
using Pen.Proxy.Events;
using Pen.Proxy.Health;
using Pen.Proxy.Platform;
using Pen.Shared.Control;

namespace Pen.Proxy.Control;

/// <summary>Answers the control channel's requests, for every connection.</summary>
/// <param name="options">The control channel's settings.</param>
/// <param name="policy">The egress policy <see cref="ControlRequest.SetPolicy"/> replaces.</param>
/// <param name="events">What <see cref="ControlRequest.Subscribe"/> subscribes to.</param>
/// <param name="readiness">What <see cref="ControlRequest.Status"/> reports.</param>
/// <param name="metrics">The counters <see cref="ControlRequest.Status"/> reports.</param>
/// <param name="stalls">The stalls <see cref="ControlRequest.Status"/> reports.</param>
/// <param name="asks">What <see cref="ControlRequest.Ask"/> and <see cref="ControlRequest.Answer"/> reach, and
/// <see cref="ControlRequest.Status"/> counts; null when the egress proxy doesn't run, as in a proxy serving only
/// the git filter.</param>
internal sealed class ControlHandler(
    IOptions<ProxyOptions> options,
    PolicyHolder policy,
    EventPublisher events,
    Readiness readiness,
    ProxyMetrics metrics,
    StallWatch stalls,
    EgressAsks? asks = null)
{
    /// <summary>Gets how long a connection has to send its hello.</summary>
    public TimeSpan HandshakeTimeout { get; } = options.Value.Control.HandshakeTimeout;

    /// <summary>Gets the egress proxy's asks, or null when it doesn't run.</summary>
    public EgressAsks? Asks => asks;

    /// <summary>Subscribes to every event published from now on.</summary>
    /// <returns>The subscription; the caller disposes it.</returns>
    public EventSubscription Subscribe() => events.Subscribe();

    /// <summary>Puts the policy in force if its revision is newer, all of it or none of it.</summary>
    /// <returns><see cref="ControlReply.Applied"/> with the request's revision, when it's now in force or the same
    /// policy already was with that revision; or an error: the policy has an entry the proxy can't match, the
    /// revision is older than the server's, or the server holds a different policy with the same revision (both
    /// errors name the server's).</returns>
    public ControlReply SetPolicy(ControlRequest.SetPolicy request)
    {
        if (request.Policy.FindInvalidEntry() is { } invalid)
        {
            return new ControlReply.Error(
                ControlErrors.InvalidPolicy, $"'{invalid}' isn't a lowercase domain or .domain wildcard");
        }
        var replacement = request.Policy.ToPolicy();
        var current = policy.TryReplace(replacement, request.Revision);
        if (ReferenceEquals(current.Policy, replacement))
            return new ControlReply.Applied(request.Revision);
        if (current.Revision != request.Revision)
        {
            return new ControlReply.Error(
                ControlErrors.StaleRevision,
                $"revision {request.Revision} is older than revision {current.Revision}, which is in force",
                current.Revision);
        }
        // Two writers chose the same revision: only a resend of the policy in force counts as applied.
        if (PolicyData.From(current.Policy).HasSameEntries(request.Policy))
            return new ControlReply.Applied(request.Revision);
        return new ControlReply.Error(
            ControlErrors.RevisionConflict,
            $"a different policy is in force with revision {current.Revision}",
            current.Revision);
    }

    /// <summary>Reports every component's readiness, the policy's revision, the counters' totals, the stalls, and
    /// the connections answering asks and the requests held.</summary>
    public ControlReply.Status ReportStatus()
    {
        var health = readiness.Snapshot();
        var components = new List<ComponentStatus>(health.Components.Count);
        foreach (var component in health.Components)
            components.Add(new(component.Component, Describe(component.State), component.Detail));
        return new(health.IsReady, components, policy.Current.Revision, metrics.ReadTotals(), ReadDumpable(),
            stalls.Stalls, asks?.Askers ?? 0, asks?.Held ?? 0);
    }

    /// <summary>Reads whether this process is dumpable, so a missing or undone <c>prctl</c> shows.</summary>
    /// <returns>The flag on Linux, where pen-proxy runs; null elsewhere, which has no such flag.</returns>
    private static bool? ReadDumpable() => OperatingSystem.IsLinux() ? Native.IsDumpable() : null;

    private static string Describe(HealthState state) => state switch
    {
        HealthState.Starting => "starting",
        HealthState.Ready => "ready",
        _ => "unhealthy",
    };
}
