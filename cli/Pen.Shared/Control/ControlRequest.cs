using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>A message from pen to pen-proxy's control channel.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = ControlJson.TypeProperty)]
[JsonDerivedType(typeof(Hello), "hello")]
[JsonDerivedType(typeof(SetPolicy), "set-policy")]
[JsonDerivedType(typeof(Subscribe), "subscribe")]
[JsonDerivedType(typeof(Status), "status")]
[JsonDerivedType(typeof(Ask), "ask")]
[JsonDerivedType(typeof(Answer), "answer")]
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

    /// <summary>Makes this connection one that answers the egress proxy's asks until it closes, answered by
    /// <see cref="ControlReply.Asking"/>.</summary>
    /// <remarks>Only a subscribed connection may ask (else <see cref="ControlErrors.NotSubscribed"/>). While any
    /// connection asks, the proxy holds a request no rule allows instead of refusing it, publishing
    /// <see cref="EgressAsked"/>; once the last one closes, every hold is refused. Right after
    /// <see cref="ControlReply.Asking"/> comes an <see cref="EgressAsked"/> for each ask open by then, and none of
    /// those again later on this connection. That list is authoritative: the asks open on the connection are exactly
    /// those it lists and those whose <see cref="EgressAsked"/> comes later. One the subscription carried before
    /// <see cref="ControlReply.Asking"/> that the list leaves out has ended, and its <see cref="EgressAskEnded"/> may
    /// never come on this connection, so a client takes asks only from the list on.</remarks>
    public sealed record Ask : ControlRequest;

    /// <summary>Decides an open ask, answered by <see cref="ControlReply.Answered"/>, or by
    /// <see cref="ControlErrors.AskEnded"/> when it has ended or another answer came first.</summary>
    /// <remarks>Only a connection that sent <see cref="Ask"/> may answer (else <see cref="ControlErrors.NotAsking"/>).
    /// </remarks>
    /// <param name="Id">The ask's id, from <see cref="EgressAsked"/>.</param>
    /// <param name="Verdict">What becomes of the requests it holds.</param>
    public sealed record Answer(long Id, AskVerdict Verdict) : ControlRequest;
}
