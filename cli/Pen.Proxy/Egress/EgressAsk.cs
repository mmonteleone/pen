using Pen.Shared.Control;

namespace Pen.Proxy.Egress;

/// <summary>One open ask: the requests held for one host and port, until one thing decides them all.</summary>
/// <remarks>Its state is <see cref="EgressAsks"/>'s, read and changed only under that one's lock.</remarks>
/// <param name="asked">The event that opened it.</param>
internal sealed class EgressAsk(EgressAsked asked)
{
    /// <summary>Gets the event that opened it: its id, host, port and deadline.</summary>
    public EgressAsked Asked { get; } = asked;

    // The requests waiting on it, which may be none once each has left.
    private readonly List<EgressHold> _holds = [];

    /// <summary>Gets or sets the timer that ends it at its deadline.</summary>
    public ITimer? Deadline { get; set; }

    /// <summary>Gets or sets whether it has ended; an ended ask decides nothing more.</summary>
    public bool Ended { get; set; }

    /// <summary>Gets how many requests wait on it.</summary>
    public int HoldCount => _holds.Count;

    /// <summary>Adds a request waiting on it.</summary>
    public void Add(EgressHold hold) => _holds.Add(hold);

    /// <summary>Removes a request that stops waiting.</summary>
    public void Remove(EgressHold hold) => _holds.Remove(hold);

    /// <summary>Decides every request waiting on it with <paramref name="ruling"/>, and lets them go.</summary>
    public void DecideAll(EgressRuling ruling)
    {
        foreach (var hold in _holds)
            hold.Decide(ruling);
        _holds.Clear();
    }
}
