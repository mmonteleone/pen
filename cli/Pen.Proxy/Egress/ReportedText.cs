using System.Buffers;

namespace Pen.Proxy.Egress;

/// <summary>Turns what a client sent into the text events and answers report: visible ASCII, and capped in length.
/// </summary>
internal static class ReportedText
{
    /// <summary>The longest host or target reported; the longest name is 253.</summary>
    public const int MaxHostLength = 256;

    /// <summary>The longest method reported.</summary>
    public const int MaxMethodLength = 32;

    /// <summary>The most of a request's start read for its method and target.</summary>
    public const int MaxRequestLineBytes = MaxMethodLength + MaxHostLength + 2;

    /// <summary>The method events name for a tunnel.</summary>
    public const string Connect = "CONNECT";

    /// <summary>Makes the text for a host or target: its first <see cref="MaxHostLength"/> bytes, each byte that
    /// isn't visible ASCII as <c>?</c>.</summary>
    public static string Host(ReadOnlySpan<byte> raw) => Create(raw, MaxHostLength);

    /// <summary>Makes the text for a method, without allocating for the common ones.</summary>
    public static string Method(ReadOnlySpan<byte> raw) => raw switch
    {
        _ when raw.SequenceEqual("GET"u8) => "GET",
        _ when raw.SequenceEqual("HEAD"u8) => "HEAD",
        _ when raw.SequenceEqual("POST"u8) => "POST",
        _ when raw.SequenceEqual("PUT"u8) => "PUT",
        _ when raw.SequenceEqual("DELETE"u8) => "DELETE",
        _ when raw.SequenceEqual("PATCH"u8) => "PATCH",
        _ when raw.SequenceEqual("OPTIONS"u8) => "OPTIONS",
        _ when raw.SequenceEqual(RequestHead.ConnectMethod) => Connect,
        _ => Create(raw, MaxMethodLength),
    };

    /// <summary>Reads the method and target from the start of a request that may be incomplete or malformed.
    /// </summary>
    /// <param name="buffer">What the client sent.</param>
    /// <returns>The method and the target, as reported.</returns>
    public static (string Method, string Target) ReadRequestLine(in ReadOnlySequence<byte> buffer)
    {
        Span<byte> start = stackalloc byte[MaxRequestLineBytes];
        var length = (int)Math.Min(buffer.Length, start.Length);
        buffer.Slice(0, length).CopyTo(start);
        return ReadRequestLine(start[..length]);
    }

    /// <summary>Reads the method and target from the start of a request that may be incomplete or malformed.
    /// </summary>
    /// <remarks>The method is what comes before the first space, and the target what comes between it and the
    /// next space or the line's end; either may be empty.</remarks>
    /// <param name="start">What the client sent, or its start.</param>
    /// <returns>The method and the target, as reported.</returns>
    public static (string Method, string Target) ReadRequestLine(ReadOnlySpan<byte> start)
    {
        var line = start[..Math.Min(start.Length, MaxRequestLineBytes)];
        var lineEnd = line.IndexOfAny("\r\n"u8);
        if (lineEnd >= 0)
            line = line[..lineEnd];

        var space = line.IndexOf((byte)' ');
        if (space < 0)
            return (Method(line), "");
        var target = line[(space + 1)..];
        var targetEnd = target.IndexOf((byte)' ');
        if (targetEnd >= 0)
            target = target[..targetEnd];
        return (Method(line[..space]), Host(target));
    }

    private static string Create(ReadOnlySpan<byte> raw, int maxLength)
    {
        var length = Math.Min(raw.Length, maxLength);
        if (length == 0)
            return "";
        Span<char> text = stackalloc char[length];
        for (var i = 0; i < length; i++)
            text[i] = raw[i] is >= 0x21 and <= 0x7E ? (char)raw[i] : '?';
        return new string(text);
    }
}
