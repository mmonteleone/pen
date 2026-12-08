using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>A domain event: something the proxy decided or did, published as data for subscribers.</summary>
/// <remarks>Hostnames and paths in events are the agent's: pen escapes them when printing.</remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(PolicyApplied), "policy-applied")]
internal abstract record ProxyEvent;

/// <summary>A new egress policy is in force.</summary>
/// <param name="Revision">Its revision.</param>
internal sealed record PolicyApplied(long Revision) : ProxyEvent;
