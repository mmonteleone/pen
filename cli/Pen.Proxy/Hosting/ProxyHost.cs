using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Events;
using Pen.Proxy.Health;
using Pen.Proxy.Protection;

namespace Pen.Proxy.Hosting;

/// <summary>Builds pen-proxy's server host: options, logging, core services and the chosen features.</summary>
internal static class ProxyHost
{
    /// <summary>Creates the host builder for the options in proxy.json.</summary>
    /// <param name="configPath">proxy.json's absolute path.</param>
    /// <param name="available">The features this build can run; proxy.json chooses among them.</param>
    /// <param name="timeProvider">The clock every service uses.</param>
    /// <returns>The builder, ready to build, or for tests to adjust first.</returns>
    /// <exception cref="ProxyConfigurationException">proxy.json is invalid or names an unknown feature.</exception>
    public static HostApplicationBuilder CreateBuilder(
        string configPath, IReadOnlyList<ProxyFeature> available, TimeProvider timeProvider) =>
        CreateBuilder(configPath, ProxyOptionsLoader.Load(configPath), available, timeProvider);

    /// <summary>Creates the host builder for <paramref name="options"/>, already loaded from proxy.json.</summary>
    /// <param name="configPath">proxy.json's absolute path, for messages.</param>
    /// <param name="options">The options loaded from it.</param>
    /// <param name="available">The features this build can run; the options choose among them.</param>
    /// <param name="timeProvider">The clock every service uses.</param>
    /// <returns>The builder, ready to build.</returns>
    /// <exception cref="ProxyConfigurationException">The options name an unknown feature.</exception>
    public static HostApplicationBuilder CreateBuilder(
        string configPath, ProxyOptions options, IReadOnlyList<ProxyFeature> available, TimeProvider timeProvider)
    {
        var selected = SelectFeatures(configPath, options.Features, available);

        // No default sources: settings come only from proxy.json, never from the environment, arguments or files
        // the working directory holds.
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
            ApplicationName = "pen-proxy",
            EnvironmentName = Environments.Production,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.ConfigureContainer(new DefaultServiceProviderFactory(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }));
        ProxyLogging.Configure(builder.Logging);
        AddCore(builder.Services, options, selected, timeProvider);
        foreach (var feature in selected)
            feature.Register(builder);
        return builder;
    }

    /// <summary>Picks the features <paramref name="names"/> asks for, in their order in the catalog.</summary>
    /// <returns>Each requested feature once.</returns>
    /// <exception cref="ProxyConfigurationException">A name isn't one of <paramref name="available"/>.</exception>
    internal static IReadOnlyList<ProxyFeature> SelectFeatures(
        string configPath, IReadOnlyList<string> names, IReadOnlyList<ProxyFeature> available)
    {
        foreach (var name in names)
        {
            if (!available.Any(feature => feature.Name == name))
            {
                var known = available.Count == 0 ? "none" : string.Join(", ", available.Select(f => f.Name));
                throw new ProxyConfigurationException(
                    $"invalid {configPath}: unknown feature '{name}' in Features (known: {known})");
            }
        }
        return [.. available.Where(feature => names.Contains(feature.Name))];
    }

    private static void AddCore(
        IServiceCollection services, ProxyOptions options, IReadOnlyList<ProxyFeature> selected,
        TimeProvider timeProvider)
    {
        // Through the options system, so IOptions, IOptionsSnapshot and IOptionsMonitor all give the loaded file.
        services.AddOptions();
        services.AddSingleton<IOptionsFactory<ProxyOptions>>(new LoadedOptionsFactory(options));
        services.AddSingleton(timeProvider);
        services.Configure<HostOptions>(host =>
        {
            host.ShutdownTimeout = options.ShutdownTimeout;
            host.ServicesStartConcurrently = true;
            // One at a time in reverse order of registration, so the event log's writer, registered before every
            // feature, drains last and writes the events the features publish while they drain.
            host.ServicesStopConcurrently = false;
            host.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.StopHost;
        });
        services.Configure<ConsoleLifetimeOptions>(lifetime => lifetime.SuppressStatusMessages = true);
        services.AddMetrics();
        services.AddSingleton<ProxyMetrics>();
        List<string> components = [ProxyLifecycle.ComponentName];
        foreach (var feature in selected)
            components.AddRange(feature.Components);
        if (EventLog.IsEnabled(options))
        {
            components.Add(EventLog.ComponentName);
            services.AddEventLog();
        }
        if (ProtectWatch.IsEnabled(options))
        {
            components.Add(ProtectWatch.ComponentName);
            services.AddProtectWatch();
        }
        services.AddSingleton(provider => new Readiness(components, provider.GetRequiredService<ILogger<Readiness>>()));
        services.AddSingleton<EventPublisher>();
        services.AddHostedService<ProxyLifecycle>();
        services.AddSingleton<StallWatch>();
        services.AddHostedService(provider => provider.GetRequiredService<StallWatch>());
    }

    /// <summary>Gives every options accessor the options already loaded and validated from proxy.json.</summary>
    private sealed class LoadedOptionsFactory(ProxyOptions options) : IOptionsFactory<ProxyOptions>
    {
        public ProxyOptions Create(string name) => options;
    }
}
