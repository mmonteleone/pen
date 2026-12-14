namespace Pen.Shared.Control;

/// <summary>One component's readiness, as <see cref="ControlReply.Status"/> reports it.</summary>
/// <param name="Name">The component.</param>
/// <param name="State">starting, ready or unhealthy.</param>
/// <param name="Detail">Why it's in that state, if it said.</param>
internal sealed record ComponentStatus(string Name, string State, string? Detail = null);
