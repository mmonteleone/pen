using System.Text.Json;
using Pen.Shared.Control;
using Pen.Shared.Egress;

namespace Pen.Tests;

/// <summary>
/// What a session's proxy watches and serves of the project, and how the agent's and proxy's containers are wired for
/// it: the git filter over a main checkout's .git, behind an empty read-only tmpfs, and the watcher everywhere.
/// </summary>
public class ProxyFilePlanTests
{
    /// <summary>What <see cref="Volumes"/> gives as the source of the fail-closed mount, an empty tmpfs.</summary>
    private const string FailClosed = "(empty tmpfs)";

    private static JsonElement Services(string json) => JsonDocument.Parse(json).RootElement.GetProperty("services");

    /// <summary>
    /// Lists a service's volumes, giving <see cref="FailClosed"/> as the source of each that's exactly the fail-closed
    /// mount: an empty tmpfs of 4 KiB with a root of mode 0555, binding nothing.
    /// </summary>
    private static List<(string? Source, string? Target, bool ReadOnly)> Volumes(JsonElement service) =>
        [.. service.GetProperty("volumes").EnumerateArray().Select(volume => (
            IsEmptyTmpfs(volume) ? FailClosed : volume.GetProperty("source").GetString(),
            volume.GetProperty("target").GetString(),
            volume.TryGetProperty("read_only", out var readOnly) && readOnly.GetBoolean()))];

    private static bool IsEmptyTmpfs(JsonElement volume) =>
        volume.GetProperty("type").GetString() == "tmpfs"
        && !volume.TryGetProperty("source", out _)
        && !volume.TryGetProperty("bind", out _)
        && volume.GetProperty("tmpfs").GetProperty("size").GetInt32() == 4096
        && volume.GetProperty("tmpfs").GetProperty("mode").GetInt32() == 0b101_101_101;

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
        Assert.Empty(plan.ProxyMounts);
        Assert.Equal(Path.Combine(repo, ".git"), Assert.Single(plan.ToGitFilterSettings()!.Exports).Root);
    }

    [Fact]
    public void AMainCheckoutsSubmodulesAreServedWithTheWorkingTreeRule_AfterItsGitDir()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Run(repo, "update-index", "--add", "--cacheinfo", "160000,0123456789abcdef0123456789abcdef01234567,sub",
            "--cacheinfo", "160000,0123456789abcdef0123456789abcdef01234567,libs/foo");
        var project = Project.Resolve(repo, t.Host());

        var plan = ProxyFilePlan.For(project, SubmoduleExports.Plan(repo, project.GitDir));

        string[] roots = [Path.Combine(repo, ".git"), Path.Combine(repo, "libs", "foo"), Path.Combine(repo, "sub")];
        Assert.Equal(roots, plan.FilterRoots);
        Assert.Equal(
            [(roots[0], "GitDir"), (roots[1], "WorkingTree"), (roots[2], "WorkingTree")],
            plan.ToGitFilterSettings()!.Exports.Select(export => (export.Root, export.Kind)));
    }

    [Fact]
    public void ALinkedWorktreeServesNoSubmodules()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Run(repo, "update-index", "--add", "--cacheinfo", "160000,0123456789abcdef0123456789abcdef01234567,sub");
        Git.Run(repo, "commit", "-q", "-m", "sub");
        var worktree = Path.Combine(t.Path, "wt");
        Git.Run(repo, "worktree", "add", "-q", worktree);

        var plan = ProxyFilePlan.For(
            Project.Resolve(worktree, t.Host()), SubmoduleExports.Plan(repo, Path.Combine(repo, ".git")));

        Assert.Empty(plan.FilterRoots);
        Assert.Empty(plan.Submodules.Checkouts);
    }

    [Fact]
    public void ALinkedWorktreesCommonDirIsServedReadWrite_WithOnlyItsEntryWritable_AndItsGitFileKeptAsItIs()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        var worktree = Path.Combine(t.Path, "wt");
        Git.Run(repo, "worktree", "add", "-q", worktree);
        var project = Project.Resolve(worktree, t.Host());
        var own = RepoScan.ResolveLinkedWorktree(project.GitDir, project.Dir);

        var plan = ProxyFilePlan.For(project,
            worktrees: WorktreeExports.Plan(worktree, own, [], new HashSet<string>()));

        var common = Path.Combine(repo, ".git");
        Assert.Equal(worktree, plan.Tree);
        Assert.Equal(common, plan.GitDir);
        Assert.Null(plan.FilterRoot);
        Assert.Equal([common], plan.FilterRoots);
        Assert.Empty(plan.ServedInTree);
        var export = Assert.Single(plan.ToGitFilterSettings()!.Exports);
        Assert.Equal((common, ProxyConfigFile.GitDirKind, true, false), (export.Root, export.Kind, export.Pinned,
            export.MainWorktree));
        Assert.Equal(["wt"], export.Worktrees);
        Assert.Equal([new Mount(common, ReadOnly: false)], plan.ProxyMounts);
        var kept = Assert.Single(plan.ToWatcherSettings().KeptFiles!);
        Assert.Equal(new ProxyConfigFile.KeptFileSettings(".git", File.ReadAllText(project.GitDir)), kept);
    }

    [Fact]
    public void ALinkedWorktreesCommonDirIsTheWatchersGitDir_BoundReadOnly_WhenNothingServesIt()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        var worktree = Path.Combine(t.Path, "wt");
        Git.Run(repo, "worktree", "add", "-q", worktree);

        var plan = ProxyFilePlan.For(Project.Resolve(worktree, t.Host()));

        Assert.Null(plan.ToGitFilterSettings());
        Assert.Equal([new Mount(Path.Combine(repo, ".git"), ReadOnly: true)], plan.ProxyMounts);
    }

    [Fact]
    public void APlainDirectoryIsWatched_WithNoGitDir()
    {
        using var t = new TempDir();
        var dir = t.Sub("plain");

        var plan = ProxyFilePlan.For(Project.Resolve(dir, t.Host()));

        Assert.Equal(new ProxyConfigFile.WatcherSettings(dir, null, plan.Kept), plan.ToWatcherSettings());
        Assert.Null(plan.FilterRoot);
        Assert.Empty(plan.ProxyMounts);
    }

    [Fact]
    public void TheAgentAndDindGetAnEmptyReadOnlyTmpfsOverTheServedGitDir_InPlaceOfTheMountsInIt()
    {
        Mount[] mounts =
        [
            new("/p/.git", false), new("/p/.git/config", true, Verify: true), new("/p/.git/hooks", true),
            new("/p/.gitinc", true, Verify: true), new("/p/.github", true), new("/p/.pen", true),
        ];
        var files = new ProxyFileWiring(new("/p", "/p/.git", "/p/.git", []));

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
        // dind gets the agent's mounts, the tmpfs over the git dir too, where proxy-dind mounts the filter.
        Assert.Equal(Volumes(agent), Volumes(services.GetProperty("dind")));
        Assert.False(services.TryGetProperty("proxy", out _));
        Assert.False(services.TryGetProperty("proxy-dind", out _));
    }

    [Fact]
    public void TheAgentGetsAnEmptyReadOnlyTmpfsOverEachSubmodulesCheckout_AndNoDockerBindOfTheDirectoriesOnTheWay()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Run(repo, "update-index", "--add", "--cacheinfo", "160000,0123456789abcdef0123456789abcdef01234567,sub",
            "--cacheinfo", "160000,0123456789abcdef0123456789abcdef01234567,libs/deep/foo");
        var project = Project.Resolve(repo, t.Host());
        var files = new ProxyFileWiring(ProxyFilePlan.For(project, SubmoduleExports.Plan(repo, project.GitDir)));
        var git = Path.Combine(repo, ".git");
        Mount[] mounts =
            [new(git, false), new(Path.Combine(git, "config"), true), new(Path.Combine(repo, ".pen"), true)];

        var services = Services(SessionCompose.GenerateOverride(
            mounts, readOnlyRoot: false, dind: new("x-dind", "dind-0011aabb"), ports: null, files));

        var agent = services.GetProperty("agent");
        string[] served = [git, Path.Combine(repo, "libs", "deep", "foo"), Path.Combine(repo, "sub")];
        Assert.Equal(
            [
                (Path.Combine(repo, ".pen"), Path.Combine(repo, ".pen"), true),
                // pen-mount binds libs and libs/deep over themselves, never following a symlink Docker would.
                .. served.Select(root => (FailClosed, root, true)),
            ],
            Volumes(agent).Where(volume => volume.Source != "tmp" && volume.Source != "var-tmp"));
        Assert.Equal(
            string.Join('\n', served), agent.GetProperty("environment").GetProperty("PEN_GIT_FILTER").GetString());
        Assert.Equal(Volumes(agent), Volumes(services.GetProperty("dind")));
        Assert.DoesNotContain(Volumes(services.GetProperty("dind")),
            volume => volume.Target == Path.Combine(repo, "libs") || volume.Target == Path.Combine(repo, "libs", "deep"));
    }

    [Fact]
    public void WithoutTheFilter_TheAgentKeepsEveryMount_AndALinkedWorktreesProxyBindsTheCommonDirReadOnly()
    {
        Mount[] mounts = [new("/r/.git", false), new("/r/.git/config", true, Verify: true), new("/wt/.pen", true)];
        var files = new ProxyFileWiring(new("/wt", "/r/.git", null, []));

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
    public void ARepoClonedInAPlainFolder_IsServedPinned_KeptByTheWatcher_AndCoveredInTheAgentsContainer()
    {
        using var t = new TempDir();
        var workspace = t.Sub("workspace");
        Git.Repo(Path.Combine(workspace, "a"));
        var nested = NestedExports.Plan(workspace, RepoGuard.CheckAtStart(workspace).Clones, new HashSet<string>());
        var plan = ProxyFilePlan.For(Project.Resolve(workspace, t.Host()), nested: nested);
        var gitDir = Path.Combine(workspace, "a", ".git");

        var agent = Services(SessionCompose.GenerateOverride([new(Path.Combine(workspace, ".pen"), true)],
            readOnlyRoot: false, dind: null, ports: null, new(plan))).GetProperty("agent");
        var json = JsonSerializer.Serialize(
            ProxyConfigFile.ForSession("/e", new EgressPolicy([], open: false, deny: [], toolDomains: []), 1,
                plan.ToWatcherSettings(), plan.ToGitFilterSettings()),
            ProxyConfigJson.Default.ProxyConfigFile);

        Assert.Null(plan.FilterRoot);
        Assert.Equal([gitDir], plan.FilterRoots);
        Assert.Equal(["a/.git"], plan.Kept);
        Assert.Contains((FailClosed, gitDir, true), Volumes(agent));
        Assert.Equal(gitDir, agent.GetProperty("environment").GetProperty("PEN_GIT_FILTER").GetString());
        Assert.Contains("\"Pinned\": true", json, StringComparison.Ordinal);
        Assert.Contains("\"Kept\": [\n      \"a/.git\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ARepoClonedInAMainCheckout_IsServedAfterItsGitDirAndSubmodules_AndOnlyItIsPinned()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Run(repo, "update-index", "--add", "--cacheinfo", "160000,0123456789abcdef0123456789abcdef01234567,sub");
        Git.Repo(Path.Combine(repo, "vendor", "lib"));
        var project = Project.Resolve(repo, t.Host());
        var nested = NestedExports.Plan(repo, RepoGuard.CheckAtStart(repo).Clones, new HashSet<string>(["sub"]));

        var plan = ProxyFilePlan.For(project, SubmoduleExports.Plan(repo, project.GitDir), nested);

        Assert.Equal(
            [(Path.Combine(repo, ".git"), "GitDir", null), (Path.Combine(repo, "sub"), "WorkingTree", null),
                (Path.Combine(repo, "vendor", "lib", ".git"), "GitDir", true)],
            plan.ToGitFilterSettings()!.Exports.Select(export => (export.Root, export.Kind, export.Pinned)));
        Assert.Equal(["vendor/lib/.git"], plan.Kept);
    }

    /// <summary>
    /// Only on macOS, where Docker's VM shares a file system that never reuses an inode number, may a pinned export go
    /// without a birth time in the proxy's container; elsewhere pen-proxy keeps its default and refuses one.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, null)]
    public void APinnedExportMayGoWithoutABirthTime_OnlyOnMacOS(bool macOS, bool? expected)
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Repo(Path.Combine(repo, "vendor", "lib"));
        var project = Project.Resolve(repo, t.Host());
        var nested = NestedExports.Plan(repo, RepoGuard.CheckAtStart(repo).Clones, new HashSet<string>());

        var plan = ProxyFilePlan.For(project, nested: nested);

        Assert.Equal(expected, plan.ToGitFilterSettings(forDind: false, macOS)!.RequireBirthTime);
        Assert.Equal(expected, plan.ToGitFilterSettings(forDind: true, macOS)!.RequireBirthTime);
        Assert.Equal(OperatingSystem.IsMacOS() ? false : null, plan.ToGitFilterSettings()!.RequireBirthTime);
    }

    [Fact]
    public void MoreExportsThanTheCapAreRefused()
    {
        ProxyFilePlan.RequireWithinCap("/p", servesGitDir: true, submodules: 49, nested: 50);

        var error = Assert.Throws<PenException>(
            () => ProxyFilePlan.RequireWithinCap("/p", servesGitDir: true, submodules: 50, nested: 50));

        Assert.Contains("pen would serve 101 git dirs and submodule checkouts (its .git, 50 submodules, 50 repos " +
            "cloned inside it), and it serves at most 100", error.Text());
    }

    [Fact]
    public void TheServedGitDirsPathIsEscapedForCompose()
    {
        var files = new ProxyFileWiring(new("/p$x", "/p$x/.git", "/p$x/.git", []));

        var agent = Services(SessionCompose.GenerateOverride([], readOnlyRoot: false, dind: null, ports: null, files))
            .GetProperty("agent");

        Assert.Equal("/p$$x/.git", agent.GetProperty("environment").GetProperty("PEN_GIT_FILTER").GetString());
        Assert.Contains((FailClosed, "/p$$x/.git", true), Volumes(agent));
    }

    /// <summary>
    /// The fail-closed mount binds nothing of the host's, so Docker Desktop for Mac leaves no ACL on the directory
    /// below it: it's an empty tmpfs, read-only, as pen-mount requires of the mount it puts the filter over.
    /// </summary>
    [Fact]
    public void TheFailClosedMountIsAnEmptyReadOnlyTmpfs_NoBind()
    {
        var files = new ProxyFileWiring(new("/p", "/p/.git", "/p/.git", []));

        var agent = Services(SessionCompose.GenerateOverride([], readOnlyRoot: false, dind: null, ports: null, files))
            .GetProperty("agent");

        var closed = Assert.Single(agent.GetProperty("volumes").EnumerateArray());
        Assert.Equal(
            """{"type":"tmpfs","target":"/p/.git","read_only":true,"tmpfs":{"size":4096,"mode":365}}""",
            JsonSerializer.Serialize(closed));
        Assert.Equal(Mount.EmptyReadOnly("/p/.git"), Assert.Single(files.SelectAgentMounts([])));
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
