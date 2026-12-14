namespace Pen.Proxy.Health;

/// <summary>A component's last reported readiness.</summary>
/// <param name="Component">The component's name.</param>
/// <param name="State">Its readiness.</param>
/// <param name="Detail">Why it's in that state, or null.</param>
internal sealed record ComponentHealth(string Component, HealthState State, string? Detail);
