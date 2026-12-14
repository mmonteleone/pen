namespace Pen.Proxy.Egress;

/// <summary>How a message's body is framed: where it ends.</summary>
/// <param name="Kind">The framing.</param>
/// <param name="Length">The body's length, for <see cref="BodyKind.Length"/>.</param>
internal readonly record struct BodyFraming(BodyKind Kind, long Length = 0)
{
    /// <summary>Gets the framing of a message with no body.</summary>
    public static BodyFraming None => new(BodyKind.None);
}

/// <summary>How a message's body ends.</summary>
internal enum BodyKind
{
    /// <summary>There's no body.</summary>
    None,

    /// <summary>After its Content-Length.</summary>
    Length,

    /// <summary>At its last chunk and trailer.</summary>
    Chunked,

    /// <summary>When the sender closes: a response only.</summary>
    UntilClose,

    /// <summary>There's no body, and another response follows: a 1xx.</summary>
    Interim,
}
