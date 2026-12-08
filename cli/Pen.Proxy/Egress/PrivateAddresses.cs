using System.Net;

namespace Pen.Proxy.Egress;

/// <summary>Tells the addresses open egress never reaches: the host, other containers, the private network and
/// metadata services.</summary>
/// <remarks>
/// The ranges are loopback (127.0.0.0/8, ::1), RFC 1918 (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16), link-local
/// (169.254.0.0/16, fe80::/10), CGNAT (100.64.0.0/10), benchmarking (198.18.0.0/15), 0.0.0.0/8, unspecified (::),
/// ULA (fc00::/7), NAT64 (64:ff9b::/96, 64:ff9b:1::/48), reserved (240.0.0.0/4), site-local (fec0::/10) and 6to4
/// (2002::/16). An IPv4-mapped IPv6 address (::ffff:0:0/96) is judged by the IPv4 address it carries, since a
/// dual-stack socket reaches that address, and so is a deprecated IPv4-compatible one (::/96), in case a stack still
/// treats it the same way.
/// </remarks>
internal static class PrivateAddresses
{
    private const int IPv4Length = 4;
    private const int IPv6Length = 16;

    /// <summary>Tells whether <paramref name="address"/> is in one of the private ranges.</summary>
    /// <remarks>Allocates nothing.</remarks>
    public static bool IsPrivate(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[IPv6Length];
        if (!address.TryWriteBytes(bytes, out var written))
            return true;
        return written switch
        {
            IPv4Length => IsPrivateIPv4(bytes[..IPv4Length]),
            IPv6Length => IsPrivateIPv6(bytes),
            _ => true,
        };
    }

    private static bool IsPrivateIPv4(ReadOnlySpan<byte> address)
    {
        var first = address[0];
        var second = address[1];
        return first switch
        {
            0 or 10 or 127 or >= 240 => true,
            100 => (second & 0xC0) == 64,
            169 => second == 254,
            172 => (second & 0xF0) == 16,
            192 => second == 168,
            198 => (second & 0xFE) == 18,
            _ => false,
        };
    }

    private static bool IsPrivateIPv6(ReadOnlySpan<byte> address)
    {
        // ::ffff:a.b.c.d
        if (address[..10].IndexOfAnyExcept((byte)0) < 0 && address[10] == 0xFF && address[11] == 0xFF)
            return IsPrivateIPv4(address[12..]);
        // ::a.b.c.d, including :: and ::1, which carry 0.0.0.0 and 0.0.0.1 and so count as 0.0.0.0/8.
        if (address[..12].IndexOfAnyExcept((byte)0) < 0)
            return IsPrivateIPv4(address[12..]);
        var first = address[0];
        var second = address[1];
        if ((first & 0xFE) == 0xFC)
            return true;
        // fe80::/10 and fec0::/10 together.
        if (first == 0xFE && (second & 0x80) == 0x80)
            return true;
        if (first == 0x20 && second == 0x02)
            return true;
        if (address[..4].SequenceEqual(Nat64Prefix))
            return address[4..12].IndexOfAnyExcept((byte)0) < 0 || address[4..6].SequenceEqual(LocalNat64Suffix);
        return false;
    }

    /// <summary>64:ff9b, the first 32 bits of both NAT64 prefixes.</summary>
    private static ReadOnlySpan<byte> Nat64Prefix => [0x00, 0x64, 0xFF, 0x9B];

    /// <summary>The 16 bits after <see cref="Nat64Prefix"/> in 64:ff9b:1::/48.</summary>
    private static ReadOnlySpan<byte> LocalNat64Suffix => [0x00, 0x01];
}
