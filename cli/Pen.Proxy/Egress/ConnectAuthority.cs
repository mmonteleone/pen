namespace Pen.Proxy.Egress;

/// <summary>Splits a CONNECT request's target, in authority form (<c>host:port</c>), into its host and port.
/// </summary>
internal static class ConnectAuthority
{
    private const int MaxPortDigits = 5;

    /// <summary>Splits <paramref name="target"/> into its host and port.</summary>
    /// <remarks>
    /// The host is left for the policy to judge, an empty one too: everything before the last colon, or a bracketed
    /// IPv6 literal with its brackets. Userinfo, a path, a query or a fragment isn't authority form, and the port
    /// must be there: 1 to 5 digits from 1 to 65535. Allocates nothing.
    /// </remarks>
    /// <param name="target">The request target: visible ASCII.</param>
    /// <param name="host">The host's range in <paramref name="target"/>.</param>
    /// <param name="port">The port.</param>
    /// <returns>Whether <paramref name="target"/> is a host and a port.</returns>
    public static bool TryParse(ReadOnlySpan<byte> target, out Range host, out int port)
    {
        host = default;
        port = 0;
        if (target.IndexOfAny("@/?#"u8) >= 0)
            return false;

        int colon;
        if (target.StartsWith((byte)'['))
        {
            var close = target.IndexOf((byte)']');
            if (close < 0 || close + 1 >= target.Length || target[close + 1] != (byte)':')
                return false;
            colon = close + 1;
        }
        else
        {
            colon = target.LastIndexOf((byte)':');
            if (colon < 0)
                return false;
        }

        if (!TryParsePort(target[(colon + 1)..], out var value))
            return false;
        host = new Range(0, colon);
        port = value;
        return true;
    }

    /// <summary>Parses a port: 1 to 5 digits, from 1 to 65535.</summary>
    internal static bool TryParsePort(ReadOnlySpan<byte> digits, out int port)
    {
        port = 0;
        if (digits.IsEmpty || digits.Length > MaxPortDigits)
            return false;
        foreach (var digit in digits)
        {
            if (!char.IsAsciiDigit((char)digit))
                return false;
            port = port * 10 + (digit - '0');
        }
        return port is > 0 and <= ushort.MaxValue;
    }
}
