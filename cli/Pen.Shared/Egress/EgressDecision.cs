namespace Pen.Shared.Egress;

/// <summary>
/// What a policy decides for a host the agent asked for, and why (<see cref="EgressPolicy.Decide"/>).
/// </summary>
/// <remarks>
/// Only <see cref="AllowedByName"/> and <see cref="AllowedByOpenEgress"/> let a request through. The checks run in
/// this order: the host's form, deny, the named allow list, open egress.
/// </remarks>
internal enum EgressDecision
{
    /// <summary>Refused: empty, too long, or not a name (<see cref="HostForm.Invalid"/>).</summary>
    InvalidName,

    /// <summary>Refused: an IP address in any form, which nothing allows.</summary>
    IpLiteral,

    /// <summary>Refused: deny covers it, which beats every allow.</summary>
    Denied,

    /// <summary>Allowed: the named allow list covers it, so it may reach any address, a private one too.</summary>
    AllowedByName,

    /// <summary>
    /// Allowed by open egress alone: only to addresses it resolves to that are all public, which the proxy checks.
    /// </summary>
    AllowedByOpenEgress,

    /// <summary>Refused: nothing allows it.</summary>
    NotAllowed,
}
