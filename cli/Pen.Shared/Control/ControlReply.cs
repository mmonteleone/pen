using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>A message from pen-proxy's control channel to pen: a reply to a request, or an event.</summary>
/// <remarks>Everything in a reply is data from the proxy container: pen escapes it when printing.</remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = ControlJson.TypeProperty)]
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(Applied), "applied")]
[JsonDerivedType(typeof(Error), "error")]
[JsonDerivedType(typeof(Status), "status")]
[JsonDerivedType(typeof(Subscribed), "subscribed")]
[JsonDerivedType(typeof(Event), "event")]
[JsonDerivedType(typeof(Dropped), "dropped")]
internal abstract record ControlReply
{
    private ControlReply()
    {
    }

    /// <summary>Answers the client's hello.</summary>
    /// <param name="Version">The protocol version the server speaks.</param>
    public sealed record Hello(int Version) : ControlReply;

    /// <summary>The policy sent with <paramref name="Revision"/> is now in force.</summary>
    /// <param name="Revision">The revision applied.</param>
    public sealed record Applied(long Revision) : ControlReply;

    /// <summary>A request, or the conversation, failed; nothing it asked for was done.</summary>
    /// <param name="Code">What failed, one of <see cref="ControlErrors"/>.</param>
    /// <param name="Message">Why, for people.</param>
    /// <param name="Revision">For <see cref="ControlErrors.StaleRevision"/> and
    /// <see cref="ControlErrors.RevisionConflict"/>, the revision the server holds.</param>
    public sealed record Error(string Code, string Message, long? Revision = null) : ControlReply;

    /// <summary>The proxy's readiness and counters.</summary>
    /// <param name="Ready">Whether every component is ready.</param>
    /// <param name="Components">Each component's readiness, by name.</param>
    /// <param name="PolicyRevision">The revision of the egress policy in force.</param>
    /// <param name="Counters">Each counter's total since the server started, by name.</param>
    /// <param name="Dumpable">Whether the server process is dumpable, which on Linux it never should be; null
    /// elsewhere.</param>
    /// <param name="Stalls">How many times the server process was held up since it started (stopped, or starved of
    /// CPU), one in progress included.</param>
    public sealed record Status(
        bool Ready,
        IReadOnlyList<ComponentStatus> Components,
        long PolicyRevision,
        IReadOnlyDictionary<string, long> Counters,
        bool? Dumpable = null,
        long Stalls = 0) : ControlReply;

    /// <summary>Events follow on this connection until the client closes it.</summary>
    public sealed record Subscribed : ControlReply;

    /// <summary>An event the proxy published.</summary>
    /// <param name="Body">The event.</param>
    public sealed record Event([property: JsonPropertyName("event")] ProxyEvent Body) : ControlReply;

    /// <summary>The subscriber was too slow, so events were lost just before the next one.</summary>
    /// <param name="Count">How many.</param>
    public sealed record Dropped(long Count) : ControlReply;
}
