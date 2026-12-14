namespace Pen.Proxy.Egress;

/// <summary>Reads a destination's response head and rewrites it for the client.</summary>
/// <remarks>
/// <para>The status line and end-to-end fields pass unchanged. Hop-by-hop fields go: Connection and the fields it
/// names, Keep-Alive, TE, Trailer, Upgrade and every <c>Proxy-</c> field. Transfer-Encoding stays, since the body
/// passes through as it came; Content-Length goes when Transfer-Encoding is there, as it doesn't frame the body
/// then. A final response gets <c>Connection: close</c>.</para>
/// <para>A head that isn't well formed HTTP/1.x, frames its body ambiguously (more than one Content-Length or
/// Transfer-Encoding, or a Content-Length that isn't just digits), or switches protocols, which the proxy never asks
/// for, is refused. Allocates nothing.</para>
/// </remarks>
internal static class ResponseRewriter
{
    /// <summary>The most the rewritten head can be longer than the destination's.</summary>
    public const int MaxGrowth = 32;

    private const int StatusLineStart = 9;
    private const int SwitchingProtocols = 101;
    private const int NoContent = 204;
    private const int NotModified = 304;

    private static ReadOnlySpan<byte> LineEnd => "\r\n"u8;

    /// <summary>Checks a response head and writes the head to send the client in its place.</summary>
    /// <param name="head">The destination's head, through its blank line.</param>
    /// <param name="forHeadRequest">Whether the request was a HEAD, whose response has no body.</param>
    /// <param name="destination">At least <paramref name="head"/>'s length and <see cref="MaxGrowth"/> more.</param>
    /// <param name="result">The rewritten head's length, and how the response's body is framed.</param>
    /// <returns>Whether the head can be forwarded.</returns>
    public static bool TryRewrite(
        ReadOnlySpan<byte> head, bool forHeadRequest, Span<byte> destination, out RewrittenHead result)
    {
        result = default;
        var lineLength = head.IndexOf(LineEnd);
        if (lineLength < 0 || !TryParseStatusLine(head[..lineLength], out var status))
            return false;
        var headersStart = lineLength + LineEnd.Length;
        if (!RequestHead.TryFindHeadersEnd(head, headersStart, out var headersEnd))
            return false;
        var block = head[headersStart..headersEnd];

        Span<Range> options = stackalloc Range[HttpFields.MaxConnectionOptions];
        var optionCount = 0;
        var lengthCount = 0;
        var length = 0L;
        var encodingCount = 0;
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
                if (++lengthCount > 1 || !HttpFields.TryParseContentLength(value, out length))
                    return false;
            }
            else if (HttpFields.Is(name, HttpFields.TransferEncoding))
            {
                if (++encodingCount > 1)
                    return false;
                chunked = HttpFields.EndsWithChunked(value);
            }
        }
        if (status == SwitchingProtocols)
            return false;
        var interim = status < 200;
        var body = ChooseFraming(status, forHeadRequest, lengthCount > 0, length, encodingCount > 0, chunked);

        var writer = new SpanWriter(destination);
        writer.Write(head[..headersStart]);
        foreach (var field in new HeaderFields(block))
        {
            var name = block[field.Name];
            var isEncoding = HttpFields.Is(name, HttpFields.TransferEncoding);
            var isLength = HttpFields.Is(name, HttpFields.ContentLength);
            if (isLength && encodingCount > 0)
                continue;
            // The fields that frame the body stay, whatever Connection names.
            if (!isEncoding && !isLength
                && (HttpFields.IsHopByHop(name) || HttpFields.IsNamedBy(name, block, options[..optionCount])))
            {
                continue;
            }
            writer.Write(block[field.Line]);
        }
        if (!interim)
            writer.Write("Connection: close\r\n"u8);
        writer.Write(LineEnd);
        if (!writer.Fits)
            return false;
        result = new RewrittenHead(writer.Written, body);
        return true;
    }

    private static BodyFraming ChooseFraming(
        int status, bool forHeadRequest, bool hasLength, long length, bool hasEncoding, bool chunked)
    {
        if (status < 200)
            return new BodyFraming(BodyKind.Interim);
        if (forHeadRequest || status is NoContent or NotModified)
            return BodyFraming.None;
        if (hasEncoding)
            return new BodyFraming(chunked ? BodyKind.Chunked : BodyKind.UntilClose);
        if (hasLength)
            return new BodyFraming(BodyKind.Length, length);
        return new BodyFraming(BodyKind.UntilClose);
    }

    /// <summary>Parses a status line: HTTP/1.0 or HTTP/1.1, a space, three digits, then nothing or a space and a
    /// reason phrase.</summary>
    private static bool TryParseStatusLine(ReadOnlySpan<byte> line, out int status)
    {
        status = 0;
        if (line.Length < StatusLineStart + 3
            || !RequestHead.IsVersion(line[..(StatusLineStart - 1)])
            || line[StatusLineStart - 1] != (byte)' ')
        {
            return false;
        }
        foreach (var digit in line.Slice(StatusLineStart, 3))
        {
            if (!char.IsAsciiDigit((char)digit))
                return false;
            status = status * 10 + (digit - '0');
        }
        var rest = line[(StatusLineStart + 3)..];
        if (rest.IsEmpty)
            return status >= 100;
        return rest[0] == (byte)' ' && !rest[1..].ContainsAnyExcept(RequestHead.FieldValueBytes) && status >= 100;
    }
}
