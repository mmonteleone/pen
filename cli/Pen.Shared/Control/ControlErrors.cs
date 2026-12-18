namespace Pen.Shared.Control;

/// <summary>The codes of <see cref="ControlReply.Error"/>.</summary>
internal static class ControlErrors
{
    /// <summary>The versions differ; the server closes the connection.</summary>
    public const string UnsupportedVersion = "unsupported-version";

    /// <summary>The first message wasn't a hello, or a hello came again; the first closes the connection.</summary>
    public const string HandshakeRequired = "handshake-required";

    /// <summary>A line wasn't one request in JSON.</summary>
    public const string Malformed = "malformed";

    /// <summary>A line was longer than <see cref="ControlProtocol.MaxLineBytes"/>; the server closes the connection.
    /// </summary>
    public const string TooLong = "too-long";

    /// <summary>The policy's revision is older than the server's, which the error names.</summary>
    public const string StaleRevision = "stale-revision";

    /// <summary>The server holds a different policy with the same revision, which the error names.</summary>
    public const string RevisionConflict = "revision-conflict";

    /// <summary>The policy has an entry the proxy can't match.</summary>
    public const string InvalidPolicy = "invalid-policy";

    /// <summary>The connection already subscribed.</summary>
    public const string AlreadySubscribed = "already-subscribed";

    /// <summary>The server has as many connections as it takes; it closes this one.</summary>
    public const string Busy = "busy";

    /// <summary>An ask came before the connection subscribed.</summary>
    public const string NotSubscribed = "not-subscribed";

    /// <summary>An answer came from a connection that didn't ask.</summary>
    public const string NotAsking = "not-asking";

    /// <summary>The ask an answer names has ended, or another answer decided it first.</summary>
    public const string AskEnded = "ask-ended";

    /// <summary>An ask came to a proxy that runs no egress proxy, so it never holds a request.</summary>
    public const string NoEgress = "no-egress";
}
