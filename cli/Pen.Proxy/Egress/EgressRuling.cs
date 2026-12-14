using Pen.Shared.Control;

namespace Pen.Proxy.Egress;

/// <summary>What the policy decided for a host and port, before any lookup (<see cref="EgressRules.Rule"/>).
/// </summary>
/// <param name="Route">Where the request may go.</param>
/// <param name="Reason">Why: the refusal's reason, or the allowance that applies.</param>
internal readonly record struct EgressRuling(EgressRoute Route, EgressReason Reason);
