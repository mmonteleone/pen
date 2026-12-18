using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Pen.Proxy.Hosting;

namespace Pen.Proxy.Egress;

/// <summary>The egress proxy feature: the agent's only way out, deciding each destination under the egress policy.
/// </summary>
internal static class EgressProxy
{
    /// <summary>The name proxy.json's <c>Features</c> list uses.</summary>
    public const string FeatureName = "egress";

    /// <summary>The readiness component the listener reports.</summary>
    public const string ComponentName = "egress";

    /// <summary>Gets the feature, for <see cref="ProxyFeatures"/>.</summary>
    public static ProxyFeature Feature { get; } =
        new(FeatureName, [ComponentName], static builder => builder.AddEgressProxy());

    /// <summary>Adds the listener and what it serves with.</summary>
    /// <param name="builder">The host builder.</param>
    /// <returns><paramref name="builder"/>.</returns>
    public static IHostApplicationBuilder AddEgressProxy(this IHostApplicationBuilder builder)
    {
        // The control channel holds the same policy.
        builder.Services.TryAddSingleton<PolicyHolder>();
        builder.Services.AddSingleton<IHostResolver, DnsHostResolver>();
        builder.Services.AddSingleton<IUpstreamConnector, SocketUpstreamConnector>();
        builder.Services.AddSingleton<EgressDialer>();
        builder.Services.AddSingleton<EgressAsks>();
        builder.Services.AddSingleton<EgressHandler>();
        builder.Services.AddSingleton<EgressListener>();
        builder.Services.AddHostedService(static provider => provider.GetRequiredService<EgressListener>());
        return builder;
    }
}
