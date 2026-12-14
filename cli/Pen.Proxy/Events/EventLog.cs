using Microsoft.Extensions.DependencyInjection;
using Pen.Proxy.Configuration;

namespace Pen.Proxy.Events;

/// <summary>The event log: every published event, written as JSON lines to files that pen reads for a session's
/// history.</summary>
/// <remarks>Not a feature proxy.json lists: every feature's events go to it, and it runs whenever
/// <see cref="EventOptions.Directory"/> is set.</remarks>
internal static class EventLog
{
    /// <summary>The readiness component the writer reports.</summary>
    public const string ComponentName = "events";

    /// <summary>Tells whether <paramref name="options"/> turn the event log on.</summary>
    public static bool IsEnabled(ProxyOptions options) => options.Events.Directory is not null;

    /// <summary>Adds the event log's writer.</summary>
    /// <param name="services">The host's services.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddEventLog(this IServiceCollection services)
    {
        services.AddSingleton<EventLogWriter>();
        services.AddHostedService(static provider => provider.GetRequiredService<EventLogWriter>());
        return services;
    }
}
