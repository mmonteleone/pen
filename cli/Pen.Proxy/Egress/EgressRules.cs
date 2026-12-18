using System.Buffers;
using System.Text;
using Pen.Shared.Control;
using Pen.Shared.Egress;

namespace Pen.Proxy.Egress;

/// <summary>The egress proxy's rules for a request, in order: other ports refused, IP literals refused, deny, named
/// allow, open egress (which the dialer finishes once it has resolved the host), and otherwise refused.</summary>
internal static class EgressRules
{
    /// <summary>The only port a CONNECT may reach.</summary>
    public const int TunnelPort = 443;

    /// <summary>The only port a plain HTTP request may reach.</summary>
    public const int HttpPort = 80;

    /// <summary>The longest host read as text: the longest name and its trailing dot.</summary>
    public const int MaxHostLength = EgressHost.MaxLength + 1;

    /// <summary>Rules on a request for <paramref name="host"/> and <paramref name="port"/>.</summary>
    /// <remarks>Allocates nothing.</remarks>
    /// <param name="policy">The policy in force.</param>
    /// <param name="host">The host as the agent sent it: visible ASCII.</param>
    /// <param name="port">The port it asked for.</param>
    /// <param name="allowedPort">The only port the request's kind may reach: <see cref="TunnelPort"/> or
    /// <see cref="HttpPort"/>.</param>
    /// <param name="name">At least <see cref="EgressHost.MaxLength"/> characters, for the normalized name.</param>
    /// <param name="nameLength">The normalized name's length in <paramref name="name"/>, whatever the ruling; 0
    /// unless <paramref name="host"/> is a name.</param>
    /// <returns>The ruling.</returns>
    public static EgressRuling Rule(
        EgressPolicy policy, ReadOnlySpan<byte> host, int port, int allowedPort, Span<char> name, out int nameLength)
    {
        // The name is normalized first, so a refusal for the port still reports it as the policy would see it.
        var form = Normalize(host, name, out nameLength);
        if (port != allowedPort)
            return Refuse(EgressReason.Port);
        if (form == HostForm.IpLiteral)
            return Refuse(EgressReason.IpLiteral);
        if (form == HostForm.Invalid)
            return Refuse(EgressReason.InvalidName);

        return RuleName(policy, name[..nameLength]);
    }

    /// <summary>Rules on a request for a normalized host name, on the port its kind may reach: the last of
    /// <see cref="Rule"/>'s steps, for a request ruled on before.</summary>
    /// <remarks>Allocates nothing.</remarks>
    /// <param name="policy">The policy in force.</param>
    /// <param name="name">The normalized name.</param>
    /// <returns>The ruling.</returns>
    public static EgressRuling RuleName(EgressPolicy policy, ReadOnlySpan<char> name) =>
        policy.DecideName(name) switch
        {
            EgressDecision.Denied => Refuse(EgressReason.Denied),
            EgressDecision.AllowedByName => new(EgressRoute.AnyAddress, EgressReason.NamedAllow),
            EgressDecision.AllowedByOpenEgress => new(EgressRoute.PublicAddresses, EgressReason.OpenEgress),
            _ => Refuse(EgressReason.NotAllowed),
        };

    /// <summary>Normalizes <paramref name="host"/>, visible ASCII, as <see cref="EgressHost.Normalize"/> does.
    /// </summary>
    private static HostForm Normalize(ReadOnlySpan<byte> host, Span<char> name, out int nameLength)
    {
        nameLength = 0;
        if (host.Length > MaxHostLength)
            return host.IndexOfAny(":[]"u8) >= 0 ? HostForm.IpLiteral : HostForm.Invalid;
        Span<char> text = stackalloc char[MaxHostLength];
        if (Ascii.ToUtf16(host, text, out var written) != OperationStatus.Done)
            return HostForm.Invalid;
        return EgressHost.Normalize(text[..written], name, out nameLength);
    }

    private static EgressRuling Refuse(EgressReason reason) => new(EgressRoute.Refuse, reason);
}
