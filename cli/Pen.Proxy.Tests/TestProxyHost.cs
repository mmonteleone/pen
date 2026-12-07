using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pen.Proxy.Hosting;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>Builds pen-proxy's real host from a proxy.json written into a temp directory, for service tests.</summary>
internal static class TestProxyHost
{
    /// <summary>Writes <paramref name="json"/> as proxy.json in <paramref name="dir"/>.</summary>
    /// <param name="dir">The test's temp directory.</param>
    /// <param name="json">proxy.json's contents.</param>
    /// <returns>proxy.json's path.</returns>
    public static string WriteConfig(TempDir dir, string json)
    {
        var path = Path.Combine(dir.Path, "proxy.json");
        File.WriteAllText(path, json);
        return path;
    }

    /// <summary>Creates the host builder as pen-proxy does, on the system clock, offering
    /// <paramref name="features"/>, without console logging.</summary>
    /// <param name="dir">The test's temp directory, for proxy.json.</param>
    /// <param name="json">proxy.json's contents.</param>
    /// <param name="features">The features the configuration may choose from.</param>
    /// <returns>The builder.</returns>
    public static HostApplicationBuilder CreateBuilder(TempDir dir, string json, params ProxyFeature[] features) =>
        CreateBuilder(dir, json, TimeProvider.System, features);

    /// <summary>Creates the host builder as pen-proxy does, on <paramref name="timeProvider"/>, offering
    /// <paramref name="features"/>, without console logging.</summary>
    /// <param name="dir">The test's temp directory, for proxy.json.</param>
    /// <param name="json">proxy.json's contents.</param>
    /// <param name="timeProvider">The clock every service uses.</param>
    /// <param name="features">The features the configuration may choose from.</param>
    /// <returns>The builder.</returns>
    public static HostApplicationBuilder CreateBuilder(
        TempDir dir, string json, TimeProvider timeProvider, params ProxyFeature[] features)
    {
        var builder = ProxyHost.CreateBuilder(WriteConfig(dir, json), features, timeProvider);
        builder.Logging.ClearProviders();
        // Tests start several hosts in one process: no console lifetime catching SIGTERM and SIGINT for them.
        builder.Services.AddSingleton<IHostLifetime, NoLifetime>();
        return builder;
    }

    /// <summary>A host lifetime that waits for nothing and handles no signals.</summary>
    private sealed class NoLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
