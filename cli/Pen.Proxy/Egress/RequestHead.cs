using System.Buffers;

namespace Pen.Proxy.Egress;

/// <summary>A client's request line and headers, as ranges into the head they were parsed from.</summary>
/// <param name="Method">The method's bytes.</param>
/// <param name="Target">The request target's bytes: an authority for CONNECT, an absolute URI for plain HTTP.</param>
/// <param name="Version">The version's bytes: HTTP/1.0 or HTTP/1.1.</param>
/// <param name="Headers">The header lines, each ending in CRLF, without the blank line that ends the head.</param>
internal readonly record struct RequestHead(Range Method, Range Target, Range Version, Range Headers)
{
    /// <summary>The method that opens a tunnel.</summary>
    public static ReadOnlySpan<byte> ConnectMethod => "CONNECT"u8;

    /// <summary>The method whose response never has a body.</summary>
    public static ReadOnlySpan<byte> HeadMethod => "HEAD"u8;

    /// <summary>What ends a request or response head: the CRLF of its last line and a blank line.</summary>
    private static ReadOnlySpan<byte> HeadEnd => "\r\n\r\n"u8;

    private static ReadOnlySpan<byte> LineEnd => "\r\n"u8;

    /// <summary>The characters of a method or a header name (RFC 9110's tchar).</summary>
    internal static readonly SearchValues<byte> TokenBytes =
        SearchValues.Create("!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"u8);

    /// <summary>The characters of a request target: visible ASCII.</summary>
    private static readonly SearchValues<byte> TargetBytes = SearchValues.Create(CreateRange(0x21, 0x7E));

    /// <summary>The characters of a header value or a reason phrase: tab, space, visible ASCII and obs-text.</summary>
    internal static readonly SearchValues<byte> FieldValueBytes =
        SearchValues.Create([(byte)'\t', .. CreateRange(0x20, 0x7E), .. CreateRange(0x80, 0xFF)]);

    /// <summary>Finds the end of the request or response head at the start of <paramref name="buffer"/>.</summary>
    /// <param name="buffer">What the peer has sent so far.</param>
    /// <param name="length">The head's length, through the blank line that ends it; 0 when it isn't all there.
    /// </param>
    /// <returns>Whether the whole head is there.</returns>
    public static bool TryFindEnd(in ReadOnlySequence<byte> buffer, out long length)
    {
        var reader = new SequenceReader<byte>(buffer);
        if (reader.TryReadTo(out ReadOnlySequence<byte> _, HeadEnd))
        {
            length = reader.Consumed;
            return true;
        }
        length = 0;
        return false;
    }

    /// <summary>Parses <paramref name="head"/>, a whole request head that <see cref="TryFindEnd"/> found.</summary>
    /// <remarks>
    /// Strict, since nothing here needs to be lenient: lines end in CRLF only, the request line's three parts are
    /// separated by one space each, the version is HTTP/1.0 or HTTP/1.1, and a header is a name, a colon and a value
    /// of allowed characters, never folded. Allocates nothing.
    /// </remarks>
    /// <param name="head">The head, ending in the blank line.</param>
    /// <param name="parsed">The parts, when it's well formed.</param>
    /// <returns>Whether it's well formed.</returns>
    public static bool TryParse(ReadOnlySpan<byte> head, out RequestHead parsed)
    {
        parsed = default;
        var lineLength = head.IndexOf(LineEnd);
        if (lineLength < 0)
            return false;
        var line = head[..lineLength];

        var methodLength = line.IndexOf((byte)' ');
        if (methodLength <= 0 || line[..methodLength].ContainsAnyExcept(TokenBytes))
            return false;
        var targetStart = methodLength + 1;
        var targetLength = line[targetStart..].IndexOf((byte)' ');
        if (targetLength <= 0 || line.Slice(targetStart, targetLength).ContainsAnyExcept(TargetBytes))
            return false;
        var versionStart = targetStart + targetLength + 1;
        if (!IsVersion(line[versionStart..]))
            return false;

        var headersStart = lineLength + LineEnd.Length;
        if (!TryFindHeadersEnd(head, headersStart, out var headersEnd))
            return false;
        parsed = new RequestHead(
            new Range(0, methodLength),
            new Range(targetStart, targetStart + targetLength),
            new Range(versionStart, lineLength),
            new Range(headersStart, headersEnd));
        return true;
    }

    /// <summary>Tells whether <paramref name="version"/> is HTTP/1.0 or HTTP/1.1, exactly.</summary>
    internal static bool IsVersion(ReadOnlySpan<byte> version) =>
        version.SequenceEqual("HTTP/1.1"u8) || version.SequenceEqual("HTTP/1.0"u8);

    /// <summary>Checks the header lines of <paramref name="head"/> from <paramref name="start"/>, through the blank
    /// line that must end it.</summary>
    /// <param name="head">A whole head, ending in the blank line.</param>
    /// <param name="start">Where its first header line starts.</param>
    /// <param name="end">Where the blank line starts: the end of the header lines.</param>
    /// <returns>Whether every line is a header field and the blank line is all that follows them.</returns>
    internal static bool TryFindHeadersEnd(ReadOnlySpan<byte> head, int start, out int end)
    {
        end = 0;
        var position = start;
        while (true)
        {
            var fieldLength = head[position..].IndexOf(LineEnd);
            if (fieldLength < 0)
                return false;
            if (fieldLength == 0)
            {
                // The blank line ends the head, and must be all that's left of it.
                if (position + LineEnd.Length != head.Length)
                    return false;
                end = position;
                return true;
            }
            if (!IsValidField(head.Slice(position, fieldLength)))
                return false;
            position += fieldLength + LineEnd.Length;
        }
    }

    /// <summary>Tells whether this request's method is <see cref="ConnectMethod"/>, in <paramref name="head"/>.
    /// </summary>
    public bool IsConnect(ReadOnlySpan<byte> head) => head[Method].SequenceEqual(ConnectMethod);

    /// <summary>Tells whether this request's method is <see cref="HeadMethod"/>, in <paramref name="head"/>.
    /// </summary>
    public bool IsHead(ReadOnlySpan<byte> head) => head[Method].SequenceEqual(HeadMethod);

    /// <summary>Tells whether <paramref name="field"/> is a header line, without its CRLF: a name, a colon, then a
    /// value.</summary>
    /// <remarks>A line starting with whitespace (obsolete folding) has no name, so it isn't one.</remarks>
    internal static bool IsValidField(ReadOnlySpan<byte> field)
    {
        var colon = field.IndexOf((byte)':');
        return colon > 0
            && !field[..colon].ContainsAnyExcept(TokenBytes)
            && !field[(colon + 1)..].ContainsAnyExcept(FieldValueBytes);
    }

    private static byte[] CreateRange(int first, int last)
    {
        var bytes = new byte[last - first + 1];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(first + i);
        return bytes;
    }
}
