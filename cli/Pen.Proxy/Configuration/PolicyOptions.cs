using System.ComponentModel.DataAnnotations;
using Pen.Shared.Control;
using Pen.Shared.Egress;

namespace Pen.Proxy.Configuration;

/// <summary>The egress policy pen-proxy starts with, until the control channel replaces it.</summary>
/// <remarks>pen keeps it current, so a restarted pen-proxy starts with the policy last applied. Left out, nothing is
/// allowed.</remarks>
internal sealed class PolicyOptions
{
    /// <summary>Gets or sets the policy's revision: a later policy must have a higher one.</summary>
    [Range(0, long.MaxValue)]
    public long Revision { get; set; }

    /// <summary>Gets or sets the domains allowed by name (<see cref="EgressPolicy.NamedAllow"/>).</summary>
    public IReadOnlyList<string> NamedAllow { get; set; } = [];

    /// <summary>Gets or sets whether open egress is on (<see cref="EgressPolicy.IsOpen"/>).</summary>
    public bool Open { get; set; }

    /// <summary>Gets or sets the denied domains.</summary>
    public IReadOnlyList<string> Deny { get; set; } = [];

    /// <summary>Gets or sets the tools' domains merged into the allow list.</summary>
    public IReadOnlyList<string> ToolDomains { get; set; } = [];

    /// <summary>Describes the policy these options set.</summary>
    public PolicyData ToData() => new(NamedAllow, Open, Deny, ToolDomains);

    /// <summary>Makes the policy these options set.</summary>
    /// <exception cref="ArgumentException">An entry of <see cref="NamedAllow"/> or <see cref="Deny"/> isn't a
    /// lowercase domain or .domain wildcard, which <c>ProxyOptionsLoader</c> checks.</exception>
    public EgressPolicy CreatePolicy() => ToData().ToPolicy();
}
