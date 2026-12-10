using Pen.Proxy.Configuration;
using Pen.Proxy.GitFilter;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class GitFilterHandoffTests
{
    [Fact]
    public void TheMountTargetsAreEachExportsRoot_ALineEach_InProxyJsonsOrder()
    {
        var options = Filtering("/w/p/.git", "/w/p/sub", "/w/p/libs/foo");

        Assert.Equal("/w/p/.git\n/w/p/sub\n/w/p/libs/foo\n", GitFilterHandoff.FormatMountTargets(options));
    }

    [Fact]
    public void WithoutTheGitFilterThereAreNoMountTargets()
    {
        var options = new ProxyOptions
        {
            Features = ["control"],
            GitFilter = new GitFilterOptions { Exports = [new GitFilterExport { Root = "/w/p/.git" }] },
        };

        Assert.Equal("", GitFilterHandoff.FormatMountTargets(options));
    }

    [Theory]
    [InlineData("3", 3)]
    [InlineData("10", 10)]
    public void ReadsTheDescriptor(string text, int expected) =>
        Assert.Equal([expected], GitFilterHandoff.ReadDescriptors(Filtering("/w/p/.git"), text));

    [Fact]
    public void ReadsADescriptorForEachExport_InOrder() =>
        Assert.Equal(
            [5, 3, 4],
            GitFilterHandoff.ReadDescriptors(Filtering("/w/p/.git", "/w/p/sub", "/w/p/lib"), "5,3,4"));

    [Fact]
    public void ReadsAnExportStartShDidntMount_AsNoDescriptor() =>
        Assert.Equal(
            [3, null, 4],
            GitFilterHandoff.ReadDescriptors(Filtering("/w/p/.git", "/w/p/sub", "/w/p/lib"), "3,-,4"));

    [Fact]
    public void EveryExportMayBeUnmounted() =>
        Assert.Equal([null, null], GitFilterHandoff.ReadDescriptors(Filtering("/w/p/.git", "/w/p/sub"), "-,-"));

    [Theory]
    [InlineData(null)]
    [InlineData("2")]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("+3")]
    [InlineData("03")]
    [InlineData(" 3")]
    [InlineData("3x")]
    [InlineData("99999999999")]
    [InlineData("3,")]
    [InlineData(",3")]
    [InlineData("3 4")]
    [InlineData("--")]
    [InlineData("- ")]
    public void RefusesAMissingOrInvalidDescriptor(string? text) =>
        Assert.Throws<ProxyConfigurationException>(
            () => GitFilterHandoff.ReadDescriptors(Filtering("/w/p/.git"), text));

    [Theory]
    [InlineData("3", "lists 1 slots for the 2 exports")]
    [InlineData("3,4,5", "lists 3 slots for the 2 exports")]
    [InlineData("-", "lists 1 slots for the 2 exports")]
    [InlineData("3,3", "lists descriptor 3 twice")]
    public void RefusesDescriptorsThatArentOneForEachExport(string text, string message)
    {
        var error = Assert.Throws<ProxyConfigurationException>(
            () => GitFilterHandoff.ReadDescriptors(Filtering("/w/p/.git", "/w/p/sub"), text));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADescriptorWithoutTheGitFilterIsRefused_AndNoneIsFine()
    {
        var options = new ProxyOptions { Features = ["egress"] };

        Assert.Empty(GitFilterHandoff.ReadDescriptors(options, null));
        Assert.Throws<ProxyConfigurationException>(() => GitFilterHandoff.ReadDescriptors(options, "3"));
    }

    [Fact]
    public void AnExportRootCanBeServedOnlyAsADirectoryReachedWithNoSymlink()
    {
        using var dir = new TempDir();
        var real = Directory.CreateDirectory(Path.Combine(dir.Path, "real", "sub")).FullName;
        var link = Path.Combine(dir.Path, "link");
        File.CreateSymbolicLink(link, Path.Combine(dir.Path, "real"));
        var file = Path.Combine(dir.Path, "file");
        File.WriteAllText(file, "");

        Assert.True(GitFilterHandoff.IsServable(real));
        Assert.True(GitFilterHandoff.IsServable(Path.Combine(dir.Path, "real")));
        foreach (var refused in new[]
            { link, Path.Combine(link, "sub"), file, Path.Combine(dir.Path, "missing"), Path.Combine(file, "x") })
        {
            Assert.False(GitFilterHandoff.IsServable(refused), refused);
        }
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("4242", 4242)]
    public void ReadsTheTarget(string text, int expected) =>
        Assert.Equal(expected, GitFilterHandoff.ReadTarget(Filtering("/w/p/.git"), text));

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("01")]
    [InlineData(" 1")]
    [InlineData("1x")]
    [InlineData("99999999999")]
    public void RefusesAMissingOrInvalidTarget(string? text) =>
        Assert.Throws<ProxyConfigurationException>(() => GitFilterHandoff.ReadTarget(Filtering("/w/p/.git"), text));

    [Fact]
    public void WithoutTheGitFilterThereIsNoTarget() =>
        Assert.Null(GitFilterHandoff.ReadTarget(new ProxyOptions { Features = ["egress"] }, "1"));

    private static ProxyOptions Filtering(params string[] roots) =>
        new()
        {
            Features = ["control", GitFilterFeature.FeatureName],
            GitFilter = new GitFilterOptions
            {
                Exports = [.. roots.Select(root => new GitFilterExport { Root = root })],
            },
        };
}
