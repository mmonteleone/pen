using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>A domain event: something the proxy decided or did, published as data for subscribers.</summary>
/// <remarks>Hostnames and paths in events are the agent's: pen escapes them when printing.</remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(PolicyApplied), "policy-applied")]
[JsonDerivedType(typeof(EgressDecided), "egress")]
internal abstract record ProxyEvent;

/// <summary>A new egress policy is in force.</summary>
/// <param name="Revision">Its revision.</param>
internal sealed record PolicyApplied(long Revision) : ProxyEvent;

/// <summary>The egress proxy decided on a request for a destination.</summary>
/// <param name="Time">When it decided.</param>
/// <param name="Client">The client's IP address.</param>
/// <param name="Method">The request's method, such as CONNECT.</param>
/// <param name="Host">The host the agent asked for: lowercased and without its trailing dot when it's a name, and
/// otherwise as sent.</param>
/// <param name="Port">The port it asked for.</param>
/// <param name="Decision">Whether the request went through.</param>
/// <param name="Reason">Why.</param>
internal sealed record EgressDecided(
    DateTimeOffset Time,
    string Client,
    string Method,
    string Host,
    int Port,
    EgressOutcome Decision,
    EgressReason Reason) : ProxyEvent;
