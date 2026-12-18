using System.Globalization;
using System.Text.Json;
using Pen.Proxy.Configuration;
using Pen.Proxy.Hosting;
using Pen.Shared.Control;
using Pen.Shared.Egress;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>proxy.json's protected paths: what pen writes binds, what's out of place is refused, and
/// <c>pen-proxy check</c> gives start.sh each before the git filter's exports.</summary>
public class ProtectOptionsTests
{
    private static ProxyOptions Load(TempDir dir, string protect, string exports = "")
    {
        var gitFilter = exports.Length == 0 ? "" : $$""", "GitFilter": { "Exports": [{{exports}}] }""";
        return ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(dir,
            $$"""
            {
              "Events": { "Directory": "/e" },
              "Watcher": { "Tree": "/w/p" },
              "Protect": { "Paths": [{{protect}}] }{{gitFilter}}
            }
            """));
    }

    [Fact]
    public void LoadsWhatPenWritesForASessionThatProtects_InItsOrder()
    {
        using var dir = new TempDir();
        var policy = new EgressPolicy([], open: false, deny: [], []);
        var file = ProxyConfigFile.ForSession("/var/log/pen-proxy", policy, revision: 1, new("/w/p", "/w/p/.git", []),
            new([new("/w/p/.git"), new("/w/p/tools/lib", ProxyConfigFile.WorkingTreeKind)]),
            new([
                new("/w/p/tools", ProxyConfigFile.SelfBindKind), new("/w/p/.vscode", ProxyConfigFile.ReadOnlyKind),
                new("/w/p/tools/x.json", ProxyConfigFile.ReadOnlyKind),
            ]));

        var options = ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(
            dir, JsonSerializer.Serialize(file, ProxyConfigJson.Default.ProxyConfigFile)));

        Assert.Equal(
            [
                ("/w/p/tools", ProtectedPathKind.SelfBind), ("/w/p/.vscode", ProtectedPathKind.ReadOnly),
                ("/w/p/tools/x.json", ProtectedPathKind.ReadOnly),
            ],
            options.Protect.Paths.Select(path => (path.Path, path.Kind)));
    }

    [Fact]
    public void ASessionThatProtectsNothingLeavesItOut()
    {
        var policy = new EgressPolicy([], open: false, deny: [], []);
        var file = ProxyConfigFile.ForSession("/var/log/pen-proxy", policy, revision: 1, new("/w/p", null, []), null);

        var json = JsonSerializer.Serialize(file, ProxyConfigJson.Default.ProxyConfigFile);

        Assert.DoesNotContain("Protect", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ADirectoryBoundOverItselfMayHoldAnExport_WhichStartShMountsAfterIt()
    {
        using var dir = new TempDir();

        var options = Load(dir, """{ "Path": "/w/p/libs", "Kind": "SelfBind" }""",
            """{ "Root": "/w/p/libs/foo", "Kind": "WorkingTree" }""");

        Assert.Single(options.Protect.Paths);
    }

    [Theory]
    [InlineData("""{ "Path": "w/p/x" }""", "Protect:Paths:0:Path must be an absolute path")]
    [InlineData("""{ "Path": "/w/p/a/../x" }""", "Protect:Paths:0:Path must be an absolute path")]
    [InlineData("""{ "Path": "/w/p/x/" }""", "Protect:Paths:0:Path must be an absolute path")]
    [InlineData("""{ "Path": "/w/p/a\nb" }""", "Protect:Paths:0:Path must be an absolute path")]
    [InlineData("""{ "Path": "/w/p" }""", "inside Watcher:Tree")]
    [InlineData("""{ "Path": "/w/pq/x" }""", "inside Watcher:Tree")]
    [InlineData("""{ "Path": "/elsewhere/x" }""", "inside Watcher:Tree")]
    [InlineData("""{ "Kind": "ReadOnly" }""", "Protect:Paths:0:Path must be")]
    [InlineData("""{ "Path": "/w/p/x", "Kind": "Writable" }""", "Kind")]
    [InlineData("""{ "Path": "/w/p/x", "Kind": 7 }""", "Protect:Paths:0:Kind must be SelfBind or ReadOnly")]
    [InlineData("""{ "Path": "/w/p/x" }, { "Path": "/w/p/x", "Kind": "SelfBind" }""", "Paths:1:Path repeats")]
    [InlineData("""{ "Path": "/w/p/a/x" }, { "Path": "/w/p/a", "Kind": "SelfBind" }""",
        "Protect:Paths:0:Path comes before the directory holding it")]
    [InlineData("""{ "Path": "/w/p/a" }, { "Path": "/w/p/a/x" }""",
        "Protect:Paths:1:Path is inside a path made read-only")]
    [InlineData("""{ "Path": "/w/p/a" }, { "Path": "/w/p/a/b", "Kind": "SelfBind" }""",
        "Protect:Paths:1:Path is inside a path made read-only")]
    [InlineData("""{ "Path": "/w/p/x", "Unknown": 1 }""", "Unknown")]
    public void RefusesAProtectedPathOutOfPlace_NamingIt(string paths, string named)
    {
        using var dir = new TempDir();

        var error = Assert.Throws<ProxyConfigurationException>(() => Load(dir, paths));

        Assert.Contains(named, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(4096, true)]
    [InlineData(4097, false)]
    public void TakesAProtectedPathOfUpToPathMaxCharacters_SoItsRecordStaysBounded(int length, bool takes)
    {
        using var dir = new TempDir();
        var at = "/w/p/" + new string('x', length - "/w/p/".Length);

        if (takes)
        {
            Assert.Equal(at, Assert.Single(Load(dir, $$"""{ "Path": "{{at}}" }""").Protect.Paths).Path);
            return;
        }
        var error = Assert.Throws<ProxyConfigurationException>(() => Load(dir, $$"""{ "Path": "{{at}}" }"""));
        Assert.Contains("of at most 4096 characters", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("00:00:00.1", true)]
    [InlineData("00:01:00", true)]
    [InlineData("00:00:00.09", false)]
    [InlineData("00:01:00.001", false)]
    public void TakesACheckIntervalFromATenthOfASecondToAMinute(string interval, bool takes)
    {
        using var dir = new TempDir();
        var path = TestProxyHost.WriteConfig(dir,
            $$"""{ "Watcher": { "Tree": "/w/p" }, "Protect": { "CheckInterval": "{{interval}}" } }""");

        if (takes)
        {
            Assert.Equal(TimeSpan.Parse(interval, CultureInfo.InvariantCulture),
                ProxyOptionsLoader.Load(path).Protect.CheckInterval);
            return;
        }
        var error = Assert.Throws<ProxyConfigurationException>(() => ProxyOptionsLoader.Load(path));
        Assert.Contains("Protect:CheckInterval must be from", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ChecksEachSecondByDefault() =>
        Assert.Equal(TimeSpan.FromSeconds(1), new ProtectOptions().CheckInterval);

    [Fact]
    public void RefusesProtectedPathsWithoutATree()
    {
        using var dir = new TempDir();
        var path = TestProxyHost.WriteConfig(
            dir, """{ "Events": { "Directory": "/e" }, "Protect": { "Paths": [{ "Path": "/w/p/x" }] } }""");

        var error = Assert.Throws<ProxyConfigurationException>(() => ProxyOptionsLoader.Load(path));

        Assert.Contains("inside Watcher:Tree", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusesProtectedPathsWithoutAnEventsDir_WhereTheirRecordIsKept()
    {
        using var dir = new TempDir();
        var path = TestProxyHost.WriteConfig(
            dir, """{ "Watcher": { "Tree": "/w/p" }, "Protect": { "Paths": [{ "Path": "/w/p/x" }] } }""");

        var error = Assert.Throws<ProxyConfigurationException>(() => ProxyOptionsLoader.Load(path));

        Assert.Contains("Protect:Paths needs Events:Directory", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/w/p/.git", "SelfBind")]
    [InlineData("/w/p/.git/hooks", "ReadOnly")]
    [InlineData("/w/p/libs", "ReadOnly")]
    [InlineData("/w/p/libs/foo", "SelfBind")]
    [InlineData("/w/p/libs/foo/src", "ReadOnly")]
    public void RefusesAProtectedPathAtInOrAroundAnExport_ButABindOverItselfHoldingOne(string protect, string kind)
    {
        using var dir = new TempDir();

        var error = Assert.Throws<ProxyConfigurationException>(() => Load(dir,
            $$"""{ "Path": "{{protect}}", "Kind": "{{kind}}" }""",
            """{ "Root": "/w/p/.git" }, { "Root": "/w/p/libs/foo", "Kind": "WorkingTree" }"""));

        Assert.Contains("Protect:Paths:0:Path overlaps the GitFilter export", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ProxyConfigFile.MaxProtectedPaths, true)]
    [InlineData(ProxyConfigFile.MaxProtectedPaths + 1, false)]
    public void TakesAtMostMaxProtectedPaths(int count, bool takes)
    {
        using var dir = new TempDir();
        var paths = string.Join(", ", Enumerable.Range(0, count).Select(i => $$"""{ "Path": "/w/p/f{{i}}" }"""));

        if (takes)
        {
            Assert.Equal(count, Load(dir, paths).Protect.Paths.Count);
            return;
        }
        var error = Assert.Throws<ProxyConfigurationException>(() => Load(dir, paths));
        Assert.Contains($"Protect:Paths must name at most {ProxyConfigFile.MaxProtectedPaths}", error.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TheMountTargetsAreTheProtectedPathsFirst_ThenTheExports()
    {
        using var dir = new TempDir();
        var options = ProxyOptionsLoader.Load(TestProxyHost.WriteConfig(dir, """
            {
              "Features": ["git-filter"],
              "Events": { "Directory": "/e" },
              "Watcher": { "Tree": "/w/p" },
              "Protect": { "Paths": [
                { "Path": "/w/p/libs", "Kind": "SelfBind" },
                { "Path": "/w/p/libs/settings.json", "Kind": "ReadOnly" },
                { "Path": "/w/p/.envrc" }
              ] },
              "GitFilter": { "Exports": [{ "Root": "/w/p/.git" }, { "Root": "/w/p/libs/foo", "Kind": "WorkingTree" }] }
            }
            """));

        Assert.Equal(
            "self-bind:/w/p/libs\nprotect:/w/p/libs/settings.json\nprotect:/w/p/.envrc\n/w/p/.git\n/w/p/libs/foo\n",
            MountTargets.Format(options));
    }

    [Fact]
    public void WithoutTheGitFilterTheMountTargetsAreTheProtectedPathsAlone()
    {
        using var dir = new TempDir();
        var options = Load(dir, """{ "Path": "/w/p/.envrc" }""");

        Assert.Equal("protect:/w/p/.envrc\n", MountTargets.Format(options));
        Assert.Equal("", MountTargets.Format(new ProxyOptions()));
    }
}
