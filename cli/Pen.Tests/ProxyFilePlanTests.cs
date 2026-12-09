using System.Text.Json;
using Pen.Shared.Control;
using Pen.Shared.Egress;

namespace Pen.Tests;

/// <summary>
/// What a session's proxy watches and serves of the project, and how the agent's and proxy's containers are wired for
/// it: the git filter over a main checkout's .git, behind an empty read-only mount, and the watcher everywhere.
/// </summary>
public class ProxyFilePlanTests
{
    private const string FailClosed = "/run/s1/git-closed";

    private static JsonElement Services(string json) => JsonDocument.Parse(json).RootElement.GetProperty("services");

    private static List<(string? Source, string? Target, bool ReadOnly)> Volumes(JsonElement service) =>
        [.. service.GetProperty("volumes").EnumerateArray().Select(volume => (
            volume.GetProperty("source").GetString(),
            volume.GetProperty("target").GetString(),
            volume.TryGetProperty("read_only", out var readOnly) && readOnly.GetBoolean()))];

    [Fact]
    public void AMainCheckoutsGitDirIsServedByTheFilter_AndIsTheWatchersGitDir()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));

        var plan = ProxyFilePlan.For(Project.Resolve(repo, t.Host()));

        Assert.Equal(repo, plan.Tree);
        Assert.Equal(Path.Combine(repo, ".git"), plan.GitDir);
        Assert.Equal(Path.Combine(repo, ".git"), plan.FilterRoot);
        Assert.Empty(plan.Kept);
        Assert.Null(plan.GitDirOutsideTree);
        Assert.Equal(Path.Combine(repo, ".git"), Assert.Single(plan.ToGitFilterSettings()!.Exports).Root);
    }

    [Fact]
    public void ALinkedWorktreesCommonDirIsTheWatchersGitDir_ButIsntServed()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        var worktree = Path.Combine(t.Path, "wt");
        Git.Run(repo, "worktree", "add", "-q", worktree);

        var plan = ProxyFilePlan.For(Project.Resolve(worktree, t.Host()));

        Assert.Equal(worktree, plan.Tree);
        Assert.Equal(Path.Combine(repo, ".git"), plan.GitDir);
        Assert.Null(plan.FilterRoot);
        Assert.Null(plan.ToGitFilterSettings());
        Assert.Equal(Path.Combine(repo, ".git"), plan.GitDirOutsideTree);
    }

    [Fact]
    public void APlainDirectoryIsWatched_WithNoGitDir()
    {
        using var t = new TempDir();
        var dir = t.Sub("plain");

        var plan = ProxyFilePlan.For(Project.Resolve(dir, t.Host()));

        Assert.Equal(new ProxyConfigFile.WatcherSettings(dir, null, plan.Kept), plan.ToWatcherSettings());
        Assert.Null(plan.FilterRoot);
        Assert.Null(plan.GitDirOutsideTree);
    }

    [Fact]
    public void TheAgentGetsTheEmptyDirOverTheServedGitDir_InPlaceOfTheMountsInIt_WhileDindKeepsThem()
    {
        Mount[] mounts =
        [
            new("/p/.git", false), new("/p/.git/config", true, Verify: true), new("/p/.git/hooks", true),
            new("/p/.gitinc", true, Verify: true), new("/p/.github", true), new("/p/.pen", true),
        ];
        var files = new ProxyFileWiring(new("/p", "/p/.git", "/p/.git", []), FailClosed);

        var services = Services(SessionCompose.GenerateOverride(
            mounts, readOnlyRoot: false, dind: new("x-dind", "dind-0011aabb"), ports: null, files));

        var agent = services.GetProperty("agent");
        Assert.Equal(
            [("/p/.gitinc", "/p/.gitinc", true), ("/p/.github", "/p/.github", true), ("/p/.pen", "/p/.pen", true),
                (FailClosed, "/p/.git", true)],
            Volumes(agent).Where(volume => volume.Source != "tmp" && volume.Source != "var-tmp"));
        Assert.Equal("/p/.git", agent.GetProperty("environment").GetProperty("PEN_GIT_FILTER").GetString());
        Assert.Equal("tcp://dind-0011aabb:2375",
            agent.GetProperty("environment").GetProperty("DOCKER_HOST").GetString());
        Assert.Equal(
            ["/p/.git", "/p/.git/config", "/p/.git/hooks", "/p/.gitinc", "/p/.github", "/p/.pen"],
            Volumes(services.GetProperty("dind")).Select(volume => volume.Target).Take(6));
        Assert.False(services.TryGetProperty("proxy", out _));
    }

    [Fact]
    public void WithoutTheFilter_TheAgentKeepsEveryMount_AndALinkedWorktreesProxyBindsTheCommonDirReadOnly()
    {
        Mount[] mounts = [new("/r/.git", false), new("/r/.git/config", true, Verify: true), new("/wt/.pen", true)];
        var files = new ProxyFileWiring(new("/wt", "/r/.git", null, []), FailClosed);

        var services = Services(SessionCompose.GenerateOverride(mounts, readOnlyRoot: false, dind: null, ports: null,
            files));

        var agent = services.GetProperty("agent");
        Assert.Equal(
            [("/r/.git", "/r/.git", false), ("/r/.git/config", "/r/.git/config", true), ("/wt/.pen", "/wt/.pen", true)],
            Volumes(agent));
        Assert.False(agent.TryGetProperty("environment", out _));
        var proxy = services.GetProperty("proxy");
        Assert.Equal([("/r/.git", "/r/.git", true)], Volumes(proxy));
        Assert.Equal(["volumes"], proxy.EnumerateObject().Select(property => property.Name));
    }

    [Fact]
    public void TheServedGitDirsPathIsEscapedForCompose()
    {
        var files = new ProxyFileWiring(new("/p$x", "/p$x/.git", "/p$x/.git", []), "/run/s$1/git-closed");

        var agent = Services(SessionCompose.GenerateOverride([], readOnlyRoot: false, dind: null, ports: null, files))
            .GetProperty("agent");

        Assert.Equal("/p$$x/.git", agent.GetProperty("environment").GetProperty("PEN_GIT_FILTER").GetString());
        Assert.Contains(("/run/s$$1/git-closed", "/p$$x/.git", true), Volumes(agent));
    }

    [Fact]
    public void ProxyJsonRunsTheGitFilterOnlyWhenItServesSomething_AndLeavesOutWhatsUnset()
    {
        var policy = new EgressPolicy([], open: false, deny: [], toolDomains: []);

        var plain = ProxyConfigFile.ForSession("/e", policy, 1, new("/p", null, []), gitFilter: null);
        var served = ProxyConfigFile.ForSession("/e", policy, 1, new("/p", "/p/.git", []), new([new("/p/.git")]));

        Assert.Equal(["control", "egress", "watcher"], plain.Features);
        Assert.Equal(["control", "egress", "watcher", "git-filter"], served.Features);
        var json = JsonSerializer.Serialize(plain, ProxyConfigJson.Default.ProxyConfigFile);
        Assert.DoesNotContain("GitFilter", json, StringComparison.Ordinal);
        Assert.DoesNotContain("GitDir", json, StringComparison.Ordinal);
        var read = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(served, ProxyConfigJson.Default.ProxyConfigFile),
            ProxyConfigJson.Default.ProxyConfigFile)!;
        Assert.Equal("/p/.git", Assert.Single(read.GitFilter!.Exports).Root);
        Assert.Equal("/p/.git", read.Watcher!.GitDir);
    }
}
