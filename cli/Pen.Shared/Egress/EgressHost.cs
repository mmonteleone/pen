using System.Buffers;

namespace Pen.Shared.Egress;

/// <summary>Normalizes the host the agent asked the proxy for into the name the policy matches.</summary>
/// <remarks>
/// <para>The rules match how Squid reads a host: ASCII case doesn't matter, a trailing dot doesn't either, and
/// every IPv4 form inet_aton takes (decimal, octal and hex parts, fewer than four parts, as in
/// 2130706433, 0x7f.1, 017700000001 and 127.1) is an address, as is anything with a colon or a bracket.</para>
/// <para>It refuses some names Squid passes to a resolver that fails: it strips only one trailing dot, and refuses
/// an empty label, a label over 63 characters, a name over <see cref="MaxLength"/>, and any character but letters,
/// digits, '-', '_' and '.'.</para>
/// </remarks>
internal static class EgressHost
{
    /// <summary>The longest name DNS takes in text form, without the trailing dot.</summary>
    public const int MaxLength = 253;

    private const int MaxLabelLength = 63;

    /// <summary>No name has one; every IPv6 literal has a colon, in brackets or not.</summary>
    private static readonly SearchValues<char> AddressMarks = SearchValues.Create(":[]");

    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    // A SearchValues rather than ContainsAnyExceptInRange, which allocates on each call.
    private static readonly SearchValues<char> Digits = SearchValues.Create("0123456789");

    /// <summary>Normalizes <paramref name="host"/> into <paramref name="destination"/>.</summary>
    /// <param name="host">The host as the agent sent it, without its port.</param>
    /// <param name="destination">At least <see cref="MaxLength"/> characters, or as many as the host has.</param>
    /// <param name="length">The normalized name's length in <paramref name="destination"/>; 0 unless a name.</param>
    /// <returns>
    /// <see cref="HostForm.Name"/> with the name lowercased and its one trailing dot stripped;
    /// <see cref="HostForm.IpLiteral"/> for an address in any form; otherwise <see cref="HostForm.Invalid"/>.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="destination"/> is too short for the name.</exception>
    public static HostForm Normalize(ReadOnlySpan<char> host, Span<char> destination, out int length)
    {
        length = 0;
        if (host.ContainsAny(AddressMarks))
            return HostForm.IpLiteral;
        if (host.EndsWith('.'))
            host = host[..^1];
        if (host.IsEmpty || host.Length > MaxLength)
            return HostForm.Invalid;
        if (destination.Length < host.Length)
            throw new ArgumentException("The destination is shorter than the host.", nameof(destination));

        var labelLength = 0;
        for (var i = 0; i < host.Length; i++)
        {
            var c = host[i];
            if (c == '.')
            {
                if (labelLength == 0)
                    return HostForm.Invalid;
                labelLength = 0;
            }
            else if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            {
                if (++labelLength > MaxLabelLength)
                    return HostForm.Invalid;
            }
            else
            {
                return HostForm.Invalid;
            }
            destination[i] = char.IsAsciiLetterUpper(c) ? (char)(c + ('a' - 'A')) : c;
        }
        if (labelLength == 0)
            return HostForm.Invalid;

        var name = destination[..host.Length];
        if (IsIpLiteral(name))
            return HostForm.IpLiteral;
        length = name.Length;
        return HostForm.Name;
    }

    /// <summary>Tells whether <paramref name="host"/> is an IP address in any form, not a name.</summary>
    /// <remarks>
    /// Broad on purpose, as Squid's pattern was: true when it has a colon or a bracket, or when every label is
    /// decimal digits (octal too) or 0x and hex digits, however many labels there are (1.2.3.4.5, 99999999999).
    /// An empty label counts as digits.
    /// </remarks>
    public static bool IsIpLiteral(ReadOnlySpan<char> host)
    {
        if (host.ContainsAny(AddressMarks))
            return true;
        foreach (var range in host.Split('.'))
        {
            if (!IsNumericLabel(host[range]))
                return false;
        }
        return true;
    }

    /// <summary>Tells whether <paramref name="label"/> is a part of an IPv4 address: digits, or 0x and hex.</summary>
    private static bool IsNumericLabel(ReadOnlySpan<char> label)
    {
        if (label is ['0', 'x' or 'X', .. var hex])
            return !hex.ContainsAnyExcept(HexDigits);
        return !label.ContainsAnyExcept(Digits);
    }
}
