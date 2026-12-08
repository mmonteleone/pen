namespace Pen.Shared.Egress;

/// <summary>What a host the agent asked for is, once normalized (<see cref="EgressHost.Normalize"/>).</summary>
internal enum HostForm
{
    /// <summary>A name, lowercased and without its trailing dot.</summary>
    Name,

    /// <summary>An IP address in any form: never allowed, so a deny can't be bypassed by an address.</summary>
    IpLiteral,

    /// <summary>Empty, too long, or not a name DNS could hold.</summary>
    Invalid,
}
