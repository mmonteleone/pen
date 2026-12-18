using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Events;
using Pen.Shared.Control;

namespace Pen.Proxy.Egress;

/// <summary>Decides on each client's request under the policy in force, opens what it allows, and publishes each
/// decision, for every connection.</summary>
/// <param name="options">The egress proxy's settings.</param>
/// <param name="policy">The policy in force, read once per request.</param>
/// <param name="dialer">What resolves and connects to allowed hosts.</param>
/// <param name="asks">What holds requests no rule allows while someone can answer.</param>
/// <param name="events">Where each decision is published.</param>
/// <param name="metrics">The counters each decision adds to.</param>
/// <param name="time">The clock, for the relay's timeouts and the events' times.</param>
/// <param name="logger">Where connections' failures are logged.</param>
internal sealed class EgressHandler(
    IOptions<ProxyOptions> options,
    PolicyHolder policy,
    EgressDialer dialer,
    EgressAsks asks,
    EventPublisher events,
    ProxyMetrics metrics,
    TimeProvider time,
    ILogger<EgressHandler> logger)
{
    /// <summary>Gets the egress proxy's settings.</summary>
    public EgressOptions Settings { get; } = options.Value.Egress;

    /// <summary>Gets the clock.</summary>
    public TimeProvider Time => time;

    /// <summary>Gets what holds requests no rule allows while someone can answer.</summary>
    public EgressAsks Asks => asks;

    /// <summary>Gets where connections' failures are logged.</summary>
    public ILogger Logger => logger;

    /// <summary>Rules on a request under the policy in force (<see cref="EgressRules.Rule"/>).</summary>
    public EgressRuling Rule(
        ReadOnlySpan<byte> host, int port, int allowedPort, Span<char> name, out int nameLength) =>
        EgressRules.Rule(policy.Current.Policy, host, port, allowedPort, name, out nameLength);

    /// <summary>Opens the connection <paramref name="ruling"/> allows, and publishes the decision.</summary>
    /// <param name="client">The client's address, for the event.</param>
    /// <param name="method">The request's method, for the event.</param>
    /// <param name="host">The normalized name when the ruling allows, and otherwise the host as reported.</param>
    /// <param name="port">The port.</param>
    /// <param name="ruling">The policy's ruling on <paramref name="host"/> and <paramref name="port"/>, or once the
    /// request was held, the ruling its hold ended with.</param>
    /// <param name="held">How long the request was held, for the event; null when it wasn't.</param>
    /// <param name="stoppingToken">Cancelled when the server stops.</param>
    /// <returns>The connection, or no connection and why.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="stoppingToken"/> was cancelled.</exception>
    public async ValueTask<DialResult> OpenAsync(
        string client,
        string method,
        string host,
        int port,
        EgressRuling ruling,
        TimeSpan? held,
        CancellationToken stoppingToken)
    {
        var result = ruling.Route == EgressRoute.Refuse
            ? new DialResult(null, EgressOutcome.Refused, ruling.Reason)
            : await dialer.DialAsync(host, port, ruling.Route, stoppingToken);
        // The dialer names the allowance by route; a "once" answer routes as a named allow.
        if (result.Outcome == EgressOutcome.Allowed && ruling.Reason == EgressReason.AllowedOnce)
            result = result with { Reason = EgressReason.AllowedOnce };
        Record(new EgressDecided(
            time.GetUtcNow(), client, method, host, port, result.Outcome, result.Reason, ToMilliseconds(held)));
        return result;
    }

    /// <summary>Rounds a hold's length up to whole milliseconds, so a request that was held never reports 0.
    /// </summary>
    private static long ToMilliseconds(TimeSpan? held) =>
        held is { } length ? Math.Max(1, (long)Math.Ceiling(length.TotalMilliseconds)) : 0;

    /// <summary>Publishes the refusal of a request the policy never saw, because it couldn't be read or isn't one
    /// the proxy serves.</summary>
    /// <param name="client">The client's address.</param>
    /// <param name="method">The method as reported (<see cref="ReportedText"/>), or empty.</param>
    /// <param name="host">The host or target as reported, or empty.</param>
    /// <param name="port">The port, or 0 when it isn't known.</param>
    /// <param name="reason"><see cref="EgressReason.Malformed"/> or <see cref="EgressReason.Unsupported"/>.</param>
    public void RecordRefusal(string client, string method, string host, int port, EgressReason reason) =>
        Record(new EgressDecided(time.GetUtcNow(), client, method, host, port, EgressOutcome.Refused, reason));

    private void Record(EgressDecided decided)
    {
        var counter = decided.Decision switch
        {
            EgressOutcome.Allowed => metrics.EgressAllowed,
            EgressOutcome.Refused => metrics.EgressRefused,
            _ => metrics.EgressUnreachable,
        };
        counter.Add(1);
        events.Publish(decided);
    }
}
