using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>A message from pen to pen-proxy's control channel.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = ControlJson.TypeProperty)]
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(SetPolicy), "set-policy")]
[JsonDerivedType(typeof(Subscribe), "subscribe")]
[JsonDerivedType(typeof(Status), "status")]
internal abstract record ControlRequest
{
    private ControlRequest()
    {
    }

    /// <summary>Opens the conversation: the first message on every connection.</summary>
    /// <param name="Version">The protocol version the client speaks (<see cref="ControlProtocol.Version"/>).</param>
    public sealed record Hello(int Version) : ControlRequest;

    /// <summary>Replaces the whole egress policy, if <paramref name="Revision"/> is newer than the server's.</summary>
    /// <param name="Revision">The policy's revision: answered by <see cref="ControlReply.Applied"/> with it, or by an
    /// error naming the server's revision when that isn't older.</param>
    /// <param name="Policy">The policy.</param>
    public sealed record SetPolicy(long Revision, PolicyData Policy) : ControlRequest;

    /// <summary>Asks for the proxy's events on this connection from now on, answered by
    /// <see cref="ControlReply.Subscribed"/>.</summary>
    public sealed record Subscribe : ControlRequest;

    /// <summary>Asks for readiness and counters, answered by <see cref="ControlReply.Status"/>.</summary>
    public sealed record Status : ControlRequest;
}
