using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>A domain event: something the proxy decided or did, published as data for subscribers.</summary>
/// <remarks>Hostnames and paths in events are the agent's: pen escapes them when printing.</remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(PolicyApplied), "policy-applied")]
[JsonDerivedType(typeof(EgressDecided), "egress")]
[JsonDerivedType(typeof(SnapshotIncomplete), "snapshot-incomplete")]
[JsonDerivedType(typeof(GitChangeRefused), "git-change-refused")]
internal abstract record ProxyEvent;

/// <summary>A new egress policy is in force.</summary>
/// <param name="Revision">Its revision.</param>
internal sealed record PolicyApplied(long Revision) : ProxyEvent;

/// <summary>The egress proxy decided on a request for a destination.</summary>
/// <remarks>A request refused before the policy saw it (<see cref="EgressReason.Malformed"/> or
/// <see cref="EgressReason.Unsupported"/>) reports what could be read of it, which may be nothing.</remarks>
/// <param name="Time">When it decided.</param>
/// <param name="Client">The client's IP address.</param>
/// <param name="Method">The request's method, such as CONNECT or GET: at most 32 characters of visible ASCII.
/// </param>
/// <param name="Host">The host the agent asked for: lowercased and without its trailing dot when it's a name, and
/// otherwise as sent, or the whole request target when the request was refused before the policy saw it; at most
/// 256 characters, each byte that isn't visible ASCII as <c>?</c>.</param>
/// <param name="Port">The port it asked for, or 0 when that isn't known.</param>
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

/// <summary>
/// The git filter's patience ran out reading a file Git replaces by rename: the file still didn't look whole, or kept
/// changing while it was read, and the filter went on with what it found.
/// </summary>
/// <param name="Time">When the patience ran out.</param>
/// <param name="Export">The export's root, as the proxy container sees it.</param>
/// <param name="Path">The file's path relative to <paramref name="Export"/>, with '/' between names.</param>
/// <param name="WaitedMilliseconds">How long the lookup kept reading it.</param>
internal sealed record SnapshotIncomplete(DateTimeOffset Time, string Export, string Path, long WaitedMilliseconds)
    : ProxyEvent;

/// <summary>The git filter refused a change the agent asked for, by its export's rules.</summary>
/// <param name="Time">When it refused.</param>
/// <param name="Export">The export's root, as the proxy container sees it.</param>
/// <param name="Operation">What the agent asked for.</param>
/// <param name="Path">The path refused, relative to <paramref name="Export"/>, with '/' between names; empty for the
/// root.</param>
/// <param name="Reason">Why, worded to follow the path.</param>
internal sealed record GitChangeRefused(
    DateTimeOffset Time, string Export, GitChange Operation, string Path, string Reason) : ProxyEvent;
