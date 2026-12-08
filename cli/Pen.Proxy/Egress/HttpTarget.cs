using System.Text;

namespace Pen.Proxy.Egress;

/// <summary>A plain HTTP request's target in absolute form (<c>http://host[:port]/path?query</c>), as ranges into
/// the target it was parsed from.</summary>
/// <param name="Host">The host: a name, an IP address, or a bracketed IPv6 literal with its brackets.</param>
/// <param name="Port">The port, 80 when the target doesn't give one.</param>
/// <param name="Path">The path and query, which may be empty or start with <c>?</c>: the origin form to send is
/// <c>/</c> followed by them unless they start with <c>/</c>.</param>
internal readonly record struct HttpTarget(Range Host, int Port, Range Path)
{
    private static ReadOnlySpan<byte> HttpScheme => "http://"u8;

    /// <summary>Parses <paramref name="target"/>, a request target of visible ASCII.</summary>
    /// <remarks>
    /// Only the http scheme is served, in any case. The host is left for the policy to judge, an empty one too.
    /// Userinfo, a fragment, and a port that's empty or out of range make the target invalid. Allocates nothing.
    /// </remarks>
    /// <param name="target">The request target.</param>
    /// <param name="parsed">Its parts, when it's an http:// URL.</param>
    /// <returns>Whether it's an http:// URL, another kind of target, or an http:// URL that's malformed.</returns>
    public static HttpTargetForm Parse(ReadOnlySpan<byte> target, out HttpTarget parsed)
    {
        parsed = default;
        if (target.Length < HttpScheme.Length || !Ascii.EqualsIgnoreCase(target[..HttpScheme.Length], HttpScheme))
            return HttpTargetForm.Unsupported;
        if (target.IndexOf((byte)'#') >= 0)
            return HttpTargetForm.Invalid;

        var authorityStart = HttpScheme.Length;
        var authorityLength = target[authorityStart..].IndexOfAny("/?"u8);
        if (authorityLength < 0)
            authorityLength = target.Length - authorityStart;
        var authority = target.Slice(authorityStart, authorityLength);
        if (authority.IndexOf((byte)'@') >= 0)
            return HttpTargetForm.Invalid;

        var hostLength = FindHostLength(authority);
        if (hostLength < 0)
            return HttpTargetForm.Invalid;
        var port = EgressRules.HttpPort;
        if (hostLength < authority.Length
            && !ConnectAuthority.TryParsePort(authority[(hostLength + 1)..], out port))
        {
            return HttpTargetForm.Invalid;
        }

        var pathStart = authorityStart + authorityLength;
        parsed = new HttpTarget(
            new Range(authorityStart, authorityStart + hostLength), port, new Range(pathStart, target.Length));
        return HttpTargetForm.Http;
    }

    /// <summary>Measures the host at the start of <paramref name="authority"/>.</summary>
    /// <returns>The host's length, after which comes nothing or a colon and the port; -1 when a bracketed literal
    /// isn't closed or is followed by anything else.</returns>
    private static int FindHostLength(ReadOnlySpan<byte> authority)
    {
        if (!authority.StartsWith((byte)'['))
        {
            var colon = authority.LastIndexOf((byte)':');
            return colon < 0 ? authority.Length : colon;
        }
        var close = authority.IndexOf((byte)']');
        if (close < 0)
            return -1;
        var hostLength = close + 1;
        if (hostLength < authority.Length && authority[hostLength] != (byte)':')
            return -1;
        return hostLength;
    }
}

/// <summary>What kind of target a request that isn't a CONNECT has (<see cref="HttpTarget.Parse"/>).</summary>
internal enum HttpTargetForm
{
    /// <summary>An http:// URL the proxy can forward.</summary>
    Http,

    /// <summary>Anything else: another scheme (https:// among them), origin form, authority form or <c>*</c>.
    /// </summary>
    Unsupported,

    /// <summary>An http:// URL with userinfo, a fragment, a bad port or an unclosed IPv6 literal.</summary>
    Invalid,
}
