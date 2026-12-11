using Pen.Proxy.Configuration;
using Pen.Proxy.GitFilter;
using Pen.Shared.Control;

namespace Pen.Proxy.Tests;

public class DescriptorBudgetTests
{
    private const string ConfigPath = "/etc/pen-proxy/proxy.json";

    // The defaults: 4096 open files and 512 kept descriptors an export, 512 egress and 16 control connections.
    private const long DefaultFilterAlone = 4096 + 512 + DescriptorBudget.Reserve;
    private const long DefaultFilterEgressAndControl = DefaultFilterAlone + 2 * 512 + 16;

    [Fact]
    public void CountsEachSelectedFeaturesDescriptorsAndTheReserve()
    {
        Assert.Equal(DefaultFilterAlone, DescriptorBudget.Required(Options(["git-filter"])));
        Assert.Equal(
            DefaultFilterEgressAndControl,
            DescriptorBudget.Required(Options(["control", "egress", "git-filter"])));
        Assert.Equal(DescriptorBudget.Reserve + 16, DescriptorBudget.Required(Options(["control"])));
    }

    [Fact]
    public void CountsTheGitFiltersBudgetsForEachExport()
    {
        var options = Options(["git-filter"], "/w/p/.git", "/w/p/lib");
        options.GitFilter.MaxOpenFiles = 65536;
        options.GitFilter.MaxKeptDescriptors = 65536;

        Assert.Equal(2L * (65536 + 65536) + DescriptorBudget.Reserve, DescriptorBudget.Required(options));
    }

    [Theory]
    [InlineData(DefaultFilterEgressAndControl)]
    [InlineData(1_048_576)]
    [InlineData(ulong.MaxValue)]
    public void SettingsThatFitTheLimitPass(ulong limit) =>
        DescriptorBudget.Check(ConfigPath, Options(["control", "egress", "git-filter"]), limit);

    [Theory]
    [InlineData(0)]
    [InlineData(1024)]
    [InlineData(DefaultFilterEgressAndControl - 1)]
    public void RefusesSettingsPastTheLimit(ulong limit)
    {
        var error = Assert.Throws<ProxyConfigurationException>(
            () => DescriptorBudget.Check(ConfigPath, Options(["control", "egress", "git-filter"]), limit));

        Assert.StartsWith(
            $"its descriptor limit ({limit}) is below the {DefaultFilterEgressAndControl} descriptors the settings " +
            $"in {ConfigPath} may hold: GitFilter:MaxOpenFiles and GitFilter:MaxKeptDescriptors for each export",
            error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TheMostExportsPenAsksForFitA512KiLimit_WithEveryOtherFeature()
    {
        var roots = Enumerable.Range(0, ProxyConfigFile.MaxExports).Select(i => $"/w/p/r{i}/.git").ToArray();

        DescriptorBudget.Check(ConfigPath, Options(["control", "egress", "git-filter"], roots), 512 * 1024);
    }

    [Fact]
    public void NothingIsCheckedWithoutTheGitFilter() =>
        DescriptorBudget.Check(ConfigPath, Options(["control", "egress"]), limit: 0);

    private static ProxyOptions Options(string[] features, params string[] roots) =>
        new()
        {
            Features = features,
            GitFilter = new GitFilterOptions
            {
                Exports = [.. (roots.Length == 0 ? ["/w/p/.git"] : roots)
                    .Select(root => new GitFilterExport { Root = root })],
            },
        };
}
