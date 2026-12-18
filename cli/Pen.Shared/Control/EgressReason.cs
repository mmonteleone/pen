using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>Why the egress proxy decided as it did (<see cref="EgressDecided"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<EgressReason>))]
internal enum EgressReason
{
    /// <summary>Allowed: the named allow list covers the host, so it may reach any address.</summary>
    [JsonStringEnumMemberName("named-allow")]
    NamedAllow,

    /// <summary>Allowed: open egress, and every address the host resolved to is public.</summary>
    [JsonStringEnumMemberName("open-egress")]
    OpenEgress,

    /// <summary>Allowed: nothing allowed the host, so the request was held, and an answer let it through once, to
    /// any address.</summary>
    [JsonStringEnumMemberName("allowed-once")]
    AllowedOnce,

    /// <summary>Refused: a port other than the one the method may reach.</summary>
    [JsonStringEnumMemberName("port")]
    Port,

    /// <summary>Refused: an IP address in any form, which nothing allows.</summary>
    [JsonStringEnumMemberName("ip-literal")]
    IpLiteral,

    /// <summary>Refused: empty, too long, or not a name DNS could hold.</summary>
    [JsonStringEnumMemberName("invalid-name")]
    InvalidName,

    /// <summary>Refused: deny covers the host.</summary>
    [JsonStringEnumMemberName("denied")]
    Denied,

    /// <summary>Refused: nothing allows the host.</summary>
    [JsonStringEnumMemberName("not-allowed")]
    NotAllowed,

    /// <summary>Refused: open egress alone allows the host, and it resolved to a private address.</summary>
    [JsonStringEnumMemberName("private-address")]
    PrivateAddress,

    /// <summary>The host resolved to no address: refused when only open egress allows it, since its addresses
    /// can't be checked, and unreachable when it's allowed by name.</summary>
    [JsonStringEnumMemberName("unresolved")]
    Unresolved,

    /// <summary>Unreachable: no connection to any of the host's addresses succeeded.</summary>
    [JsonStringEnumMemberName("connect-failed")]
    ConnectFailed,

    /// <summary>Unreachable: resolving and connecting took longer than the connect timeout.</summary>
    [JsonStringEnumMemberName("timeout")]
    Timeout,

    /// <summary>Refused before the policy saw it: the request isn't well formed HTTP/1.x, its head is over the size
    /// limit or wasn't all sent within the request timeout, or its body's framing is ambiguous.</summary>
    [JsonStringEnumMemberName("malformed")]
    Malformed,

    /// <summary>Refused before the policy saw it: a well-formed request the proxy doesn't serve, such as one for an
    /// https:// URL or one in origin form.</summary>
    [JsonStringEnumMemberName("unsupported")]
    Unsupported,
}
