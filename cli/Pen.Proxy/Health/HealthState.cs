namespace Pen.Proxy.Health;

/// <summary>A component's readiness.</summary>
internal enum HealthState
{
    /// <summary>Starting up and not yet serving.</summary>
    Starting,

    /// <summary>Serving.</summary>
    Ready,

    /// <summary>Unable to serve.</summary>
    Unhealthy,
}
