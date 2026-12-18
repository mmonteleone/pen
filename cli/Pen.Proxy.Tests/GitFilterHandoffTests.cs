using Pen.Proxy.Configuration;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Platform;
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
    public void APinnedExportsMountTargetSaysSo()
    {
        var options = Filtering("/w/p/.git", "/w/p/vendor/lib/.git");
        options.GitFilter.Exports[1].Pinned = true;

        Assert.Equal("/w/p/.git\npinned:/w/p/vendor/lib/.git\n", GitFilterHandoff.FormatMountTargets(options));
    }

    [Fact]
    public void AReadOnlyExportsMountTargetSaysSo_BeforeItsPin()
    {
        var options = Filtering("/w/p/.git", "/w/r/.git", "/w/s/.git");
        options.GitFilter.Exports[1].ReadOnly = true;
        options.GitFilter.Exports[1].Pinned = true;
        options.GitFilter.Exports[2].ReadOnly = true;

        Assert.Equal("/w/p/.git\nread-only:pinned:/w/r/.git\nread-only:/w/s/.git\n",
            GitFilterHandoff.FormatMountTargets(options));
    }

    [Fact]
    public void ThePinsAreTheRootsPenMountMountedThePinnedExportsOver()
    {
        var options = Filtering("/w/p/.git", "/w/p/a/.git", "/w/p/b/.git");
        options.GitFilter.Exports[1].Pinned = true;
        options.GitFilter.Exports[2].Pinned = true;

        var pins = GitFilterHandoff.ReadPins(options, [3, 4, null], "66306:12:-,66306:4567:1765400000.123456789,-");

        Assert.Null(pins.Find("/w/p/.git"));
        var born = DateTime.UnixEpoch.AddSeconds(1765400000).AddTicks(1234567);
        Assert.Equal(new RootPin(new FileId(66306, 4567), born), pins.Find("/w/p/a/.git"));
        Assert.Null(pins.Find("/w/p/b/.git"));
    }

    [Fact]
    public void APinWithoutABirthTime_PinsByDeviceAndInodeAlone_WhereNoBirthTimeIsRequired()
    {
        var options = Filtering("/w/p/a/.git");
        options.GitFilter.Exports[0].Pinned = true;
        options.GitFilter.RequireBirthTime = false;

        var pin = GitFilterHandoff.ReadPins(options, [3], "1:2:-").Find("/w/p/a/.git");

        Assert.Equal(new RootPin(new FileId(1, 2), null), pin);
    }

    [Fact]
    public void APinWithoutABirthTime_IsRefusedByDefault()
    {
        var options = Filtering("/w/p/.git", "/w/p/a/.git");
        options.GitFilter.Exports[1].Pinned = true;
        Assert.True(options.GitFilter.RequireBirthTime);

        var error = Assert.Throws<ProxyConfigurationException>(
            () => GitFilterHandoff.ReadPins(options, [3, 4], "1:2:-,1:3:-"));

        Assert.Contains("the pinned export /w/p/a/.git records no birth time", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnUnpinnedExportOrOneNotMounted_NeedsNoBirthTime()
    {
        var options = Filtering("/w/p/.git", "/w/p/a/.git");
        options.GitFilter.Exports[1].Pinned = true;

        var pins = GitFilterHandoff.ReadPins(options, [3, null], "1:2:-,-");

        Assert.Null(pins.Find("/w/p/a/.git"));
    }

    [Fact]
    public void APinMatchesTheDirectoryOnlyWithItsBirthTime_WhereItHasOne()
    {
        var born = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        var stat = new FileStat(new FileId(1, 2), 0x1ED, 0, born, born, born, born);

        Assert.True(new RootPin(new FileId(1, 2), born).Matches(stat));
        // ext4 gives a .git made where another was removed the removed one's inode, but not its birth time.
        Assert.False(new RootPin(new FileId(1, 2), born).Matches(stat with { BirthTime = born.AddTicks(1) }));
        Assert.False(new RootPin(new FileId(1, 2), born).Matches(stat with { BirthTime = null }));
        Assert.False(new RootPin(new FileId(1, 3), born).Matches(stat));
        Assert.True(new RootPin(new FileId(1, 2), null).Matches(stat with { BirthTime = born.AddTicks(1) }));
    }

    [Theory]
    [InlineData(null, "needs PEN_PROXY_ROOT_IDS")]
    [InlineData("1:2:-", "lists 1 slots for the 2 exports")]
    [InlineData("1:2:-,-", "names no root for the pinned export /w/p/a/.git")]
    [InlineData("1:2:-,x:3:-", "must list device:inode:birth")]
    [InlineData("1:2:-,3", "must list device:inode:birth")]
    [InlineData("1:2:-,1:3", "must list device:inode:birth")]
    [InlineData("1:2:-,:3:-", "must list device:inode:birth")]
    [InlineData("1:2:-,1:-3:-", "must list device:inode:birth")]
    [InlineData("1:2:-,1:3:4", "must list device:inode:birth")]
    [InlineData("1:2:-,1:3:4.1000000000", "must list device:inode:birth")]
    [InlineData("1:2:-,1:3:-4.5", "must list device:inode:birth")]
    [InlineData("1:2:-,1:3:4.5:6", "must list device:inode:birth")]
    public void RefusesMissingOrInvalidPins(string? text, string message)
    {
        var options = Filtering("/w/p/.git", "/w/p/a/.git");
        options.GitFilter.Exports[1].Pinned = true;

        var error = Assert.Throws<ProxyConfigurationException>(
            () => GitFilterHandoff.ReadPins(options, [3, 4], text));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WithoutTheGitFilterThereAreNoPins() =>
        Assert.Null(GitFilterHandoff.ReadPins(new ProxyOptions { Features = ["egress"] }, [], null).Find("/w/p"));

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

    [Fact]
    public void ProtectedPathsHaveATargetWithoutTheGitFilter()
    {
        var options = new ProxyOptions
        {
            Features = ["egress"],
            Protect = new() { Paths = [new() { Path = "/w/p/.envrc" }] },
        };

        Assert.Equal(1, GitFilterHandoff.ReadTarget(options, "1"));
        var error = Assert.Throws<ProxyConfigurationException>(() => GitFilterHandoff.ReadTarget(options, null));
        Assert.Contains("Protect:Paths needs PEN_PROXY_TARGET", error.Message, StringComparison.Ordinal);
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
