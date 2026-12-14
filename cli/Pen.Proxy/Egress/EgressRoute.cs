namespace Pen.Proxy.Egress;

/// <summary>Where the policy lets a request go, before any lookup (<see cref="EgressRules.Rule"/>).</summary>
internal enum EgressRoute
{
    /// <summary>Nowhere: refused.</summary>
    Refuse,

    /// <summary>To any address the host resolves to, a private one too.</summary>
    AnyAddress,

    /// <summary>Only when every address the host resolves to is public, and then only to those.</summary>
    PublicAddresses,
}
