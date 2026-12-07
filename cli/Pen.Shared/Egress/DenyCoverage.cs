namespace Pen.Shared.Egress;

/// <summary>How much of an allowed domain a deny entry takes (<see cref="EgressDomains.FindDenyCoverage"/>).</summary>
internal enum DenyCoverage
{
    /// <summary>None of it.</summary>
    None,

    /// <summary>All of it: the entry is the domain, or a wildcard over it.</summary>
    All,

    /// <summary>Part of it: the entry is under the domain's wildcard.</summary>
    Part,
}
