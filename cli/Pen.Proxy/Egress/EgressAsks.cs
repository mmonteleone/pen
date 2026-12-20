using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Events;
using Pen.Shared.Control;

namespace Pen.Proxy.Egress;

/// <summary>Holds requests no rule allows while a connection on the control channel can answer for them, and
/// decides them by the answer, a policy put in force, the deadline, the last asker leaving or the server stopping.
/// </summary>
/// <remarks>
/// <para>Requests for the same host and port wait on one ask (<see cref="EgressAsk"/>), whose deadline is fixed when it
/// opens. Each way an ask ends but an allowing policy or a "once" answer refuses what it holds, and a held request is
/// never let through on the ruling it had before it was held.</para>
/// <para>Every change is made under one lock, and the events go out under it too, so an ask's
/// <see cref="EgressAsked"/> comes before its <see cref="EgressAskEnded"/>, and policies reach the asks in revision
/// order: <see cref="PolicyHolder.Replaced"/> calls in under the holder's own lock, and a request held meanwhile
/// catches up with the policy in force first.</para>
/// <para>A request the policy allows never comes here, and one it refuses comes only once its connection has read
/// <see cref="Askers"/>, one volatile count, and found someone asking.</para>
/// </remarks>
internal sealed class EgressAsks
{
    private static readonly EgressRuling NotAllowed = new(EgressRoute.Refuse, EgressReason.NotAllowed);
    private static readonly EgressRuling AllowedOnce = new(EgressRoute.AnyAddress, EgressReason.AllowedOnce);

    private readonly EgressAskOptions _settings;
    private readonly PolicyHolder _policy;
    private readonly EventPublisher _events;
    private readonly ProxyMetrics _metrics;
    private readonly TimeProvider _time;

    private readonly Lock _gate = new();
    private readonly Dictionary<(string Host, int Port), EgressAsk> _open = [];

    // Written under _gate; the counts are read without it.
    private int _askers;
    private int _held;
    private long _lastId;
    private long _ruledRevision;

    /// <summary>Starts with no asks, ruling on the policy in force from now on.</summary>
    /// <param name="options">The egress proxy's settings, for the hold's limits.</param>
    /// <param name="policy">The policy in force, whose replacements rule on open asks again.</param>
    /// <param name="events">Where asks opening and ending are published.</param>
    /// <param name="metrics">The counters holds add to.</param>
    /// <param name="time">The clock for the asks' deadlines and the events' times.</param>
    public EgressAsks(
        IOptions<ProxyOptions> options,
        PolicyHolder policy,
        EventPublisher events,
        ProxyMetrics metrics,
        TimeProvider time)
    {
        _settings = options.Value.Egress.Ask;
        _policy = policy;
        _events = events;
        _metrics = metrics;
        _time = time;
        lock (_gate)
            _ruledRevision = policy.Current.Revision;
        policy.Replaced += Rule;
    }

    /// <summary>Gets how many connections answer asks now.</summary>
    public int Askers => Volatile.Read(ref _askers);

    /// <summary>Gets how many requests wait on asks now.</summary>
    public int Held => Volatile.Read(ref _held);

    /// <summary>Counts one more connection that answers asks, until <see cref="RemoveAsker"/>.</summary>
    public void AddAsker()
    {
        lock (_gate)
            Volatile.Write(ref _askers, _askers + 1);
    }

    /// <summary>Counts one connection fewer; once none answers, ends every ask, refusing what each holds.</summary>
    public void RemoveAsker()
    {
        lock (_gate)
        {
            Volatile.Write(ref _askers, _askers - 1);
            if (_askers > 0)
                return;
            foreach (var ask in _open.Values.ToList())
                End(ask, AskOutcome.NoAskers, NotAllowed);
        }
    }

    /// <summary>Lists the open asks, oldest first.</summary>
    /// <param name="through">The highest id given to an ask so far: every ask with an id up to it that's still open
    /// is listed, and every ask opened later has a higher one.</param>
    /// <returns>The event that opened each.</returns>
    public IReadOnlyList<EgressAsked> ListOpen(out long through)
    {
        lock (_gate)
        {
            through = _lastId;
            List<EgressAsked> open = new(_open.Count);
            foreach (var ask in _open.Values)
                open.Add(ask.Asked);
            open.Sort(static (first, second) => first.Id.CompareTo(second.Id));
            return open;
        }
    }

    /// <summary>Holds a request the policy refused as <see cref="EgressReason.NotAllowed"/>, if someone can answer
    /// and no limit stops it, joining the open ask for its host and port or opening one.</summary>
    /// <param name="client">The client's address, for a new ask's event.</param>
    /// <param name="method">The request's method, for a new ask's event.</param>
    /// <param name="host">The normalized host name.</param>
    /// <param name="port">The port, the one its kind may reach.</param>
    /// <param name="ruling">When it isn't held, the ruling to go on with now: the policy in force's, which may have
    /// changed since the request was ruled on, or <see cref="EgressReason.NotAllowed"/>'s refusal.</param>
    /// <returns>The hold to wait on, or null when the request isn't held.</returns>
    public EgressHold? TryHold(string client, string method, string host, int port, out EgressRuling ruling)
    {
        ruling = NotAllowed;
        if (Askers == 0)
            return null;
        lock (_gate)
        {
            if (_askers == 0)
                return null;
            var current = _policy.Current;
            RuleOpenAsks(current);
            var now = EgressRules.RuleName(current.Policy, host);
            if (now != NotAllowed)
            {
                ruling = now;
                return null;
            }
            if (_held >= _settings.MaxHeldConnections)
            {
                _metrics.EgressHoldLimited.Add(1);
                return null;
            }
            var opened = false;
            if (!_open.TryGetValue((host, port), out var ask))
            {
                if (_open.Count >= _settings.MaxAsks)
                {
                    _metrics.EgressHoldLimited.Add(1);
                    return null;
                }
                ask = Open(client, method, host, port);
                opened = true;
            }
            var hold = new EgressHold(this, ask);
            ask.Add(hold);
            Volatile.Write(ref _held, _held + 1);
            _metrics.EgressHeld.Add(1);
            // Only once its request counts, so whoever sees the ask finds it in Held.
            if (opened)
                _events.Publish(ask.Asked);
            return hold;
        }
    }

    /// <summary>Decides the open ask <paramref name="id"/> by an answer.</summary>
    /// <param name="id">The ask's id.</param>
    /// <param name="verdict">The answer.</param>
    /// <returns>Whether it decided the ask: false when the ask has ended, an earlier answer included, or the policy in
    /// force decides it first.</returns>
    public bool Answer(long id, AskVerdict verdict)
    {
        lock (_gate)
        {
            // A policy put in force whose rule on the asks hasn't run yet decides first, so a "once" never lets through
            // a host it denies or ends an ask it allows: every ask still open is one the policy in force doesn't allow.
            RuleOpenAsks(_policy.Current);
            foreach (var ask in _open.Values)
            {
                if (ask.Asked.Id != id)
                    continue;
                if (verdict == AskVerdict.Once)
                    End(ask, AskOutcome.Once, AllowedOnce);
                else
                    End(ask, AskOutcome.Refused, NotAllowed);
                return true;
            }
            return false;
        }
    }

    /// <summary>Ends <paramref name="ask"/> because the server is stopping, refusing what it holds.</summary>
    public void Stop(EgressAsk ask)
    {
        lock (_gate)
            End(ask, AskOutcome.Stopping, NotAllowed);
    }

    /// <summary>Ends every open ask because the server is stopping, refusing what each holds.</summary>
    public void StopAll()
    {
        lock (_gate)
        {
            foreach (var ask in _open.Values.ToList())
                End(ask, AskOutcome.Stopping, NotAllowed);
        }
    }

    /// <summary>Refuses <paramref name="hold"/>'s request, which stops waiting, if nothing has decided it; its ask goes
    /// on, for the requests still waiting and any that join it.</summary>
    public void Leave(EgressHold hold)
    {
        lock (_gate)
        {
            if (hold.IsDecided)
                return;
            hold.Ask.Remove(hold);
            Volatile.Write(ref _held, _held - 1);
            hold.Decide(NotAllowed);
        }
    }

    /// <summary>Rules on the open asks under a policy just put in force.</summary>
    private void Rule(PolicySnapshot replacement)
    {
        lock (_gate)
            RuleOpenAsks(replacement);
    }

    /// <summary>Rules on each open ask under <paramref name="snapshot"/>, unless a policy as new has been ruled on:
    /// ends those it allows, letting their requests go on under it, and those it denies, refusing them.</summary>
    private void RuleOpenAsks(PolicySnapshot snapshot)
    {
        if (snapshot.Revision <= _ruledRevision)
            return;
        _ruledRevision = snapshot.Revision;
        if (_open.Count == 0)
            return;
        foreach (var ask in _open.Values.ToList())
        {
            var ruling = EgressRules.RuleName(snapshot.Policy, ask.Asked.Host);
            if (ruling.Route != EgressRoute.Refuse)
                End(ask, AskOutcome.Allowed, ruling);
            else if (ruling.Reason == EgressReason.Denied)
                End(ask, AskOutcome.Denied, ruling);
        }
    }

    /// <summary>Opens an ask for <paramref name="host"/> and <paramref name="port"/>, which the caller publishes once
    /// it holds its first request.</summary>
    private EgressAsk Open(string client, string method, string host, int port)
    {
        var now = _time.GetUtcNow();
        _lastId++;
        var ask = new EgressAsk(new(_lastId, now, client, method, host, port, now + _settings.HoldTimeout));
        _open.Add((host, port), ask);
        ask.Deadline = _time.CreateTimer(
            _ =>
            {
                lock (_gate)
                    End(ask, AskOutcome.Timeout, NotAllowed);
            },
            null,
            _settings.HoldTimeout,
            Timeout.InfiniteTimeSpan);
        return ask;
    }

    /// <summary>Ends <paramref name="ask"/>, if it hasn't ended, publishing why and deciding each request it holds
    /// with <paramref name="ruling"/>. The caller holds the lock.</summary>
    private void End(EgressAsk ask, AskOutcome outcome, EgressRuling ruling)
    {
        if (ask.Ended)
            return;
        ask.Ended = true;
        _open.Remove((ask.Asked.Host, ask.Asked.Port));
        ask.Deadline?.Dispose();
        Volatile.Write(ref _held, _held - ask.HoldCount);
        _events.Publish(new EgressAskEnded(ask.Asked.Id, _time.GetUtcNow(), outcome));
        ask.DecideAll(ruling);
    }
}
