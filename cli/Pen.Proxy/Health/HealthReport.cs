namespace Pen.Proxy.Health;

/// <summary>A snapshot of every component's readiness.</summary>
/// <param name="Components">Each component's last report, ordered by name.</param>
internal sealed record HealthReport(IReadOnlyList<ComponentHealth> Components)
{
    /// <summary>Gets whether every component is ready, and there is at least one.</summary>
    /// <remarks>Each component the host and the chosen features declare is in the report, starting until it reports
    /// otherwise.</remarks>
    public bool IsReady
    {
        get
        {
            foreach (var component in Components)
            {
                if (component.State is not HealthState.Ready)
                    return false;
            }
            return Components.Count > 0;
        }
    }
}
