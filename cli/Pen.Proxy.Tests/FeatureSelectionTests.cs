using Microsoft.Extensions.DependencyInjection;
using Pen.Proxy.Configuration;
using Pen.Proxy.Hosting;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class FeatureSelectionTests
{
    private sealed class AlphaMarker;

    private sealed class BetaMarker;

    private static readonly ProxyFeature Alpha =
        new("alpha", [], builder => builder.Services.AddSingleton<AlphaMarker>());

    private static readonly ProxyFeature Beta =
        new("beta", [], builder => builder.Services.AddSingleton<BetaMarker>());

    [Fact]
    public void RegistersOnlyTheFeaturesTheConfigurationNames()
    {
        using var dir = new TempDir();

        using var host = TestProxyHost.CreateBuilder(dir, """{ "Features": ["beta"] }""", Alpha, Beta).Build();

        Assert.Null(host.Services.GetService<AlphaMarker>());
        Assert.NotNull(host.Services.GetService<BetaMarker>());
    }

    [Fact]
    public void RegistersNothingWhenNoFeatureIsNamed()
    {
        using var dir = new TempDir();

        using var host = TestProxyHost.CreateBuilder(dir, "{}", Alpha, Beta).Build();

        Assert.Null(host.Services.GetService<AlphaMarker>());
        Assert.Null(host.Services.GetService<BetaMarker>());
    }

    [Fact]
    public void RegistersAFeatureNamedTwiceOnce()
    {
        var calls = 0;
        var counted = new ProxyFeature("counted", [], _ => calls++);

        var selected = ProxyHost.SelectFeatures("proxy.json", ["counted", "counted"], [counted]);

        Assert.Equal([counted], selected);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("""{ "Features": ["gamma"] }""", "unknown feature 'gamma' in Features (known: alpha, beta)")]
    [InlineData("""{ "Features": ["Alpha"] }""", "unknown feature 'Alpha' in Features (known: alpha, beta)")]
    public void RefusesAnUnknownFeature(string json, string expected)
    {
        using var dir = new TempDir();

        var error = Assert.Throws<ProxyConfigurationException>(
            () => TestProxyHost.CreateBuilder(dir, json, Alpha, Beta));

        Assert.EndsWith(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SaysSoWhenNoFeatureIsKnown()
    {
        var error = Assert.Throws<ProxyConfigurationException>(
            () => ProxyHost.SelectFeatures("proxy.json", ["egress-proxy"], []));

        Assert.EndsWith("(known: none)", error.Message, StringComparison.Ordinal);
    }
}
