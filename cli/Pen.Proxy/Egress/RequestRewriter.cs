namespace Pen.Proxy.Egress;

/// <summary>Rewrites a plain HTTP request's head for its destination.</summary>
/// <remarks>
/// <para>The request line takes origin form. Host is replaced by the name the policy ruled on, so no other header can
/// steer the request elsewhere. Hop-by-hop fields go: Connection and the fields it names, Keep-Alive, TE, Trailer,
/// Transfer-Encoding, Upgrade, and every <c>Proxy-</c> field. Nothing is added about the client (no Via, no
/// X-Forwarded-For). The body's framing is written afresh, and <c>Connection: close</c> ends the head.</para>
/// <para>Framing that two readers could take differently is refused: Content-Length with Transfer-Encoding, more
/// than one of either, a Content-Length that isn't just digits, a coding other than chunked, and
/// Transfer-Encoding in HTTP/1.0. Allocates nothing.</para>
/// </remarks>
internal static class RequestRewriter
{
    /// <summary>The most the rewritten head can be longer than the client's: the Host, framing and Connection fields
    /// it adds, and a <c>/</c> before the path.</summary>
    public const int MaxGrowth = 512;

    private static ReadOnlySpan<byte> LineEnd => "\r\n"u8;

    /// <summary>Checks a request head's framing and writes the head to send in its place.</summary>
    /// <param name="head">The client's head, through its blank line.</param>
    /// <param name="parsed">Its parts.</param>
    /// <param name="target">Its target's parts, as ranges into the target.</param>
    /// <param name="host">The normalized name the policy ruled on, at most <see cref="EgressRules.MaxHostLength"/>
    /// characters of ASCII.</param>
    /// <param name="destination">At least <paramref name="head"/>'s length and <see cref="MaxGrowth"/> more.</param>
    /// <param name="result">The rewritten head's length, and how the request's body is framed.</param>
    /// <returns>False when the framing is ambiguous or unsupported, or a Connection option isn't a field name.
    /// </returns>
    public static bool TryRewrite(
        ReadOnlySpan<byte> head,
        in RequestHead parsed,
        in HttpTarget target,
        ReadOnlySpan<char> host,
        Span<byte> destination,
        out RewrittenHead result)
    {
        result = default;
        var block = head[parsed.Headers];
        Span<Range> options = stackalloc Range[HttpFields.MaxConnectionOptions];
        if (!TryReadFraming(block, head[parsed.Version], options, out var optionCount, out var body))
            return false;

        var writer = new SpanWriter(destination);
        writer.Write(head[parsed.Method]);
        writer.Write((byte)' ');
        var path = head[parsed.Target][target.Path];
        if (path.IsEmpty || path[0] != (byte)'/')
            writer.Write((byte)'/');
        writer.Write(path);
        writer.Write((byte)' ');
        writer.Write(head[parsed.Version]);
        writer.Write(LineEnd);
        foreach (var field in new HeaderFields(block))
        {
            var name = block[field.Name];
            if (HttpFields.Is(name, HttpFields.Host)
                || HttpFields.Is(name, HttpFields.ContentLength)
                || HttpFields.IsHopByHop(name)
                || HttpFields.IsNamedBy(name, block, options[..optionCount]))
            {
                continue;
            }
            writer.Write(block[field.Line]);
        }
        writer.Write("Host: "u8);
        writer.WriteAscii(host);
        writer.Write(LineEnd);
        if (body.Kind == BodyKind.Length)
        {
            writer.Write("Content-Length: "u8);
            writer.WriteDecimal(body.Length);
            writer.Write(LineEnd);
        }
        else if (body.Kind == BodyKind.Chunked)
        {
            writer.Write("Transfer-Encoding: chunked\r\n"u8);
        }
        writer.Write("Connection: close\r\n\r\n"u8);
        if (!writer.Fits)
            return false;
        result = new RewrittenHead(writer.Written, body);
        return true;
    }

    /// <summary>Reads the Connection options and the body's framing from a request's header block.</summary>
    private static bool TryReadFraming(
        ReadOnlySpan<byte> block, ReadOnlySpan<byte> version, Span<Range> options, out int optionCount,
        out BodyFraming body)
    {
        optionCount = 0;
        body = BodyFraming.None;
        var hasLength = false;
        var length = 0L;
        var chunked = false;
        foreach (var field in new HeaderFields(block))
        {
            var name = block[field.Name];
            var value = block[field.Value];
            if (HttpFields.Is(name, HttpFields.Connection))
            {
                if (!HttpFields.TryAddConnectionOptions(block, field.Value, options, ref optionCount))
                    return false;
            }
            else if (HttpFields.Is(name, HttpFields.ContentLength))
            {
                if (hasLength || !HttpFields.TryParseContentLength(value, out length))
                    return false;
                hasLength = true;
            }
            else if (HttpFields.Is(name, HttpFields.TransferEncoding))
            {
                if (chunked || !HttpFields.IsChunked(value))
                    return false;
                chunked = true;
            }
        }

        if (chunked)
        {
            // HTTP/1.0 has no transfer codings, so a reader could take the body as unframed.
            if (hasLength || version.SequenceEqual("HTTP/1.0"u8))
                return false;
            body = new BodyFraming(BodyKind.Chunked);
        }
        else if (hasLength)
        {
            body = new BodyFraming(BodyKind.Length, length);
        }
        return true;
    }
}

/// <summary>A head rewritten for forwarding.</summary>
/// <param name="Length">Its length in the buffer it was written to.</param>
/// <param name="Body">How the message's body is framed.</param>
internal readonly record struct RewrittenHead(int Length, BodyFraming Body);
