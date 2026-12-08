using System.Text;

namespace Pen.Proxy.Egress;

/// <summary>What forwarding needs to know about header fields: which are hop-by-hop, and how a body is framed.
/// </summary>
/// <remarks>Names compare without regard to ASCII case. Allocates nothing.</remarks>
internal static class HttpFields
{
    /// <summary>The most options a message's Connection fields may list together.</summary>
    public const int MaxConnectionOptions = 32;

    /// <summary>The most digits a Content-Length may have, which keeps it within a <see cref="long"/>.</summary>
    private const int MaxLengthDigits = 18;

    public static ReadOnlySpan<byte> Connection => "Connection"u8;

    public static ReadOnlySpan<byte> Host => "Host"u8;

    public static ReadOnlySpan<byte> ContentLength => "Content-Length"u8;

    public static ReadOnlySpan<byte> TransferEncoding => "Transfer-Encoding"u8;

    private static ReadOnlySpan<byte> ProxyPrefix => "Proxy-"u8;

    private static ReadOnlySpan<byte> Chunked => "chunked"u8;

    /// <summary>Tells whether <paramref name="value"/> is optional whitespace: a space or a tab.</summary>
    public static bool IsWhitespace(byte value) => value is (byte)' ' or (byte)'\t';

    /// <summary>Tells whether <paramref name="name"/> is <paramref name="expected"/>, in any case.</summary>
    public static bool Is(ReadOnlySpan<byte> name, ReadOnlySpan<byte> expected) =>
        Ascii.EqualsIgnoreCase(name, expected);

    /// <summary>Tells whether <paramref name="name"/> is a field that's only for one connection: Connection,
    /// Keep-Alive, TE, Trailer, Transfer-Encoding, Upgrade, or any field starting with <c>Proxy-</c>
    /// (Proxy-Connection and Proxy-Authorization among them).</summary>
    public static bool IsHopByHop(ReadOnlySpan<byte> name) =>
        Is(name, Connection)
        || Is(name, "Keep-Alive"u8)
        || Is(name, "TE"u8)
        || Is(name, "Trailer"u8)
        || Is(name, TransferEncoding)
        || Is(name, "Upgrade"u8)
        || (name.Length >= ProxyPrefix.Length && Is(name[..ProxyPrefix.Length], ProxyPrefix));

    /// <summary>Adds the options a Connection field lists to <paramref name="options"/>.</summary>
    /// <param name="block">The header block the field is in.</param>
    /// <param name="value">The field's value, in <paramref name="block"/>.</param>
    /// <param name="options">Where each option's range in <paramref name="block"/> is added.</param>
    /// <param name="count">How many of <paramref name="options"/> are filled.</param>
    /// <returns>False when an option isn't a field name, or there are more than <paramref name="options"/> holds.
    /// </returns>
    public static bool TryAddConnectionOptions(
        ReadOnlySpan<byte> block, Range value, Span<Range> options, ref int count)
    {
        var (start, length) = value.GetOffsetAndLength(block.Length);
        var end = start + length;
        var position = start;
        while (position <= end)
        {
            var elementLength = block[position..end].IndexOf((byte)',');
            var elementEnd = elementLength < 0 ? end : position + elementLength;
            var optionStart = position;
            var optionEnd = elementEnd;
            while (optionStart < optionEnd && IsWhitespace(block[optionStart]))
                optionStart++;
            while (optionEnd > optionStart && IsWhitespace(block[optionEnd - 1]))
                optionEnd--;
            // Empty elements are allowed and mean nothing.
            if (optionEnd > optionStart)
            {
                if (block[optionStart..optionEnd].ContainsAnyExcept(RequestHead.TokenBytes) || count == options.Length)
                    return false;
                options[count++] = new Range(optionStart, optionEnd);
            }
            position = elementEnd + 1;
        }
        return true;
    }

    /// <summary>Tells whether one of <paramref name="options"/>, ranges in <paramref name="block"/>, names
    /// <paramref name="name"/>.</summary>
    public static bool IsNamedBy(ReadOnlySpan<byte> name, ReadOnlySpan<byte> block, ReadOnlySpan<Range> options)
    {
        foreach (var option in options)
        {
            if (Is(name, block[option]))
                return true;
        }
        return false;
    }

    /// <summary>Parses a Content-Length value: digits only, one length and no list.</summary>
    public static bool TryParseContentLength(ReadOnlySpan<byte> value, out long length)
    {
        length = 0;
        if (value.IsEmpty || value.Length > MaxLengthDigits)
            return false;
        foreach (var digit in value)
        {
            if (!char.IsAsciiDigit((char)digit))
                return false;
            length = length * 10 + (digit - '0');
        }
        return true;
    }

    /// <summary>Tells whether a Transfer-Encoding value is exactly <c>chunked</c>, the only coding a request may
    /// have here.</summary>
    public static bool IsChunked(ReadOnlySpan<byte> value) => Is(value, Chunked);

    /// <summary>Tells whether a Transfer-Encoding value's last coding is <c>chunked</c>, which frames the body.
    /// </summary>
    public static bool EndsWithChunked(ReadOnlySpan<byte> value)
    {
        var comma = value.LastIndexOf((byte)',');
        var last = value[(comma + 1)..];
        while (!last.IsEmpty && IsWhitespace(last[0]))
            last = last[1..];
        return IsChunked(last);
    }
}
