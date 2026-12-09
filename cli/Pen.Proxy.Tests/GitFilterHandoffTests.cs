using Pen.Proxy.Configuration;
using Pen.Proxy.GitFilter;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class GitFilterHandoffTests
{
    private const string ConfigPath = "/etc/pen-proxy/proxy.json";

    [Fact]
    public void TheMountTargetMustBeTheExportsRoot()
    {
        var options = Filtering("/w/p/.git");

        GitFilterHandoff.CheckMount(ConfigPath, options, "/w/p/.git");
    }

    [Theory]
    [InlineData("/w/p")]
    [InlineData("/w/p/.git/")]
    [InlineData("/w/p/.GIT")]
    [InlineData("/w/other/.git")]
    [InlineData("/etc")]
    public void RefusesAMountTargetOutsideTheExports(string mount)
    {
        var options = Filtering("/w/p/.git");

        var error = Assert.Throws<ProxyConfigurationException>(
            () => GitFilterHandoff.CheckMount(ConfigPath, options, mount));

        Assert.Equal(
            $"the mount target {mount} isn't one of the exports in {ConfigPath} (GitFilter:Exports)", error.Message);
    }

    [Fact]
    public void RefusesAnExportThatIsntMounted()
    {
        var options = Filtering("/w/p/.git", "/w/p/lib");

        var error = Assert.Throws<ProxyConfigurationException>(
            () => GitFilterHandoff.CheckMount(ConfigPath, options, "/w/p/.git"));

        Assert.Contains("GitFilter:Exports:1", error.Message, StringComparison.Ordinal);
        Assert.Contains("isn't mounted", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheGitFilterNeedsAMountTarget()
    {
        var error = Assert.Throws<ProxyConfigurationException>(
            () => GitFilterHandoff.CheckMount(ConfigPath, Filtering("/w/p/.git"), null));

        Assert.Contains(GitFilterHandoff.MountVariable, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AMountTargetWithoutTheGitFilterIsRefused_AndNoneIsFine()
    {
        var options = new ProxyOptions { Features = ["control"] };

        GitFilterHandoff.CheckMount(ConfigPath, options, null);
        var error = Assert.Throws<ProxyConfigurationException>(
            () => GitFilterHandoff.CheckMount(ConfigPath, options, "/w/p/.git"));

        Assert.Contains("doesn't run git-filter", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("3", 3)]
    [InlineData("10", 10)]
    public void ReadsTheDescriptor(string text, int expected) =>
        Assert.Equal(expected, GitFilterHandoff.ReadDescriptor(Filtering("/w/p/.git"), text));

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
    public void RefusesAMissingOrInvalidDescriptor(string? text) =>
        Assert.Throws<ProxyConfigurationException>(
            () => GitFilterHandoff.ReadDescriptor(Filtering("/w/p/.git"), text));

    [Fact]
    public void ADescriptorWithoutTheGitFilterIsRefused_AndNoneIsFine()
    {
        var options = new ProxyOptions { Features = ["egress"] };

        Assert.Null(GitFilterHandoff.ReadDescriptor(options, null));
        Assert.Throws<ProxyConfigurationException>(() => GitFilterHandoff.ReadDescriptor(options, "3"));
    }

    [Fact]
    public void AnExportRootMustBeADirectoryHere_NotASymlink()
    {
        using var dir = new TempDir();
        var real = Directory.CreateDirectory(Path.Combine(dir.Path, "real")).FullName;
        var link = Path.Combine(dir.Path, "link");
        File.CreateSymbolicLink(link, real);
        var file = Path.Combine(dir.Path, "file");
        File.WriteAllText(file, "");

        GitFilterHandoff.CheckExportRoots(Filtering(real));
        foreach (var refused in new[] { link, file, Path.Combine(dir.Path, "missing") })
        {
            var error = Assert.Throws<ProxyConfigurationException>(
                () => GitFilterHandoff.CheckExportRoots(Filtering(refused)));
            Assert.Contains(refused, error.Message, StringComparison.Ordinal);
        }
    }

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
