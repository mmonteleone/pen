using Pen.Sessions;
using Pen.Shared.Control;

namespace Pen.Commands;

/// <summary>An ask a session's proxy holds requests for, as pen watch keeps it.</summary>
/// <param name="session">The asking session.</param>
/// <param name="stream">The subscription it came on, which an answer goes back on.</param>
/// <param name="asked">The ask.</param>
/// <param name="order">When pen watch took it, among all asks, for the order they're shown in.</param>
/// <param name="receivedAt">When pen watch took it, as a timestamp of its clock.</param>
/// <param name="listed">Whether it opened before pen watch asked, so it was listed then.</param>
internal sealed class WatchedAsk(
    WatchedSession session, ProxyEventStream stream, EgressAsked asked, long order, long receivedAt, bool listed)
{
    public WatchedSession Session { get; } = session;

    /// <summary>Gets the subscription it came on.</summary>
    public ProxyEventStream Stream { get; } = stream;

    public EgressAsked Asked { get; } = asked;

    /// <summary>Gets when pen watch took it, among all asks.</summary>
    public long Order { get; } = order;

    /// <summary>Gets when pen watch took it, as a timestamp of its clock: its time left counts from here, never from
    /// the proxy's clock, which may not agree with the host's.</summary>
    public long ReceivedAt { get; } = receivedAt;

    /// <summary>Gets whether it opened before pen watch asked, and so was listed then: its time left can't count
    /// from <see cref="ReceivedAt"/>, which may be well after it opened.</summary>
    public bool Listed { get; } = listed;

    /// <summary>Gets how long the proxy holds it from when it asked: its deadline less its time, both on the proxy's
    /// clock; zero if the deadline comes first.</summary>
    public TimeSpan Hold =>
        Asked.Deadline > Asked.Time ? Asked.Deadline - Asked.Time : TimeSpan.Zero;

    /// <summary>Gets or sets whether it has ended, and so holds nothing any more.</summary>
    public bool HasEnded { get; set; }

    /// <summary>Gets or sets what ended it; null while it's open, or when the connection to the proxy or the session
    /// ended under it.</summary>
    public AskOutcome? Outcome { get; set; }

    /// <summary>Gets or sets whether its session has ended, so that nothing can be allowed or denied in it.</summary>
    public bool SessionEnded { get; set; }
}
