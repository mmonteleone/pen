using Microsoft.Extensions.Logging;

namespace Pen.Proxy.Health;

/// <summary>Collects each component's readiness, which features report as they start, serve and fail.</summary>
internal sealed partial class Readiness
{
    private readonly ILogger<Readiness> _logger;
    private readonly Lock _gate = new();
    private readonly SortedDictionary<string, ComponentHealth> _components = new(StringComparer.Ordinal);

    /// <summary>Creates the collection, with each expected component starting until it reports.</summary>
    /// <param name="expected">The components the host and the chosen features declare.</param>
    /// <param name="logger">Where changes of state are logged.</param>
    public Readiness(IEnumerable<string> expected, ILogger<Readiness> logger)
    {
        _logger = logger;
        foreach (var component in expected)
            _components[component] = new ComponentHealth(component, HealthState.Starting, null);
    }

    /// <summary>Records <paramref name="component"/>'s readiness, logging a change of state.</summary>
    /// <param name="component">The component's name.</param>
    /// <param name="state">Its readiness.</param>
    /// <param name="detail">Why it's in that state, or null.</param>
    /// <exception cref="ArgumentException"><paramref name="component"/> wasn't declared: a misnamed component
    /// would otherwise leave the declared one starting forever.</exception>
    public void Report(string component, HealthState state, string? detail)
    {
        bool changed;
        lock (_gate)
        {
            if (!_components.TryGetValue(component, out var previous))
                throw new ArgumentException($"undeclared readiness component '{component}'", nameof(component));
            changed = previous.State != state;
            _components[component] = new ComponentHealth(component, state, detail);
        }
        if (!changed)
            return;
        if (detail is null)
            LogStateChanged(_logger, component, state);
        else
            LogStateChangedWithDetail(_logger, component, state, detail);
    }

    /// <summary>Takes a snapshot of every component's last report.</summary>
    /// <returns>The snapshot, ordered by component name.</returns>
    public HealthReport Snapshot()
    {
        lock (_gate)
            return new HealthReport([.. _components.Values]);
    }

    [LoggerMessage(EventId = 20, Level = LogLevel.Information, Message = "{Component} is {State}")]
    private static partial void LogStateChanged(ILogger logger, string component, HealthState state);

    [LoggerMessage(EventId = 21, Level = LogLevel.Information, Message = "{Component} is {State}: {Detail}")]
    private static partial void LogStateChangedWithDetail(
        ILogger logger, string component, HealthState state, string detail);
}
