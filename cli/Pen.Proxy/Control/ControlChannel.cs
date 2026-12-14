using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Pen.Proxy.Egress;
using Pen.Proxy.Hosting;

namespace Pen.Proxy.Control;

/// <summary>The control channel feature: pen's two-way connection to pen-proxy, over a Unix socket.</summary>
internal static class ControlChannel
{
    /// <summary>The name proxy.json's <c>Features</c> list uses.</summary>
    public const string FeatureName = "control";

    /// <summary>The readiness component the control server reports.</summary>
    public const string ComponentName = "control";

    /// <summary>Gets the feature, for <see cref="ProxyFeatures"/>.</summary>
    public static ProxyFeature Feature { get; } =
        new(FeatureName, [ComponentName], static builder => builder.AddControlChannel());

    /// <summary>Adds the control server and what it serves.</summary>
    /// <param name="builder">The host builder.</param>
    /// <returns><paramref name="builder"/>.</returns>
    public static IHostApplicationBuilder AddControlChannel(this IHostApplicationBuilder builder)
    {
        // The egress proxy holds the same policy.
        builder.Services.TryAddSingleton<PolicyHolder>();
        builder.Services.AddSingleton<ControlHandler>();
        builder.Services.AddHostedService<ControlServer>();
        return builder;
    }
}
