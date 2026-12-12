using System.Text.Json;
using Pen.Shared.Control;

namespace Pen.Tests;

/// <summary>
/// Linked worktrees whose common dirs are outside the project: the project itself, or a folder of them as workspace
/// tools make (each .git file's gitdir through a symlink outside the project), validated, planned as git filter exports
/// of their common dirs, and wired for the proxy and the agent.
/// </summary>
public class LinkedWorktreeExportsTests
{
    private static readonly HashSet<string> NoGitlinks = new(StringComparer.Ordinal);

    /// <summary>
    /// Makes main/&lt;repo&gt; for each of <paramref name="repos"/> and a worktree of each in
    /// ws/issue/&lt;repo&gt;, its .git file pointing through a symlink in ws/.gitdirs/issue/, as a workspace tool
    /// makes them.
    /// </summary>
    /// <returns>The folder of worktrees, the main repos' dir and the symlinks' dir.</returns>
    private static (string Ws, string Main, string Links) Workspace(TempDir t, params string[] repos)
    {
        var main = t.Sub("main");
        var ws = t.Sub("ws", "issue");
        var links = t.Sub("ws", ".gitdirs", "issue");
        foreach (var repo in repos)
            AddLinked(Path.Combine(main, repo), ws, links, repo);
        return (ws, main, links);
    }

    /// <summary>Adds a worktree of <paramref name="repo"/> at ws/<paramref name="name"/> with its gitdir through a
    /// symlink in <paramref name="links"/>, making the repo if it isn't there.</summary>
    private static string AddLinked(string repo, string ws, string links, string name)
    {
        if (!Directory.Exists(repo))
            Git.Repo(repo);
        var worktree = Path.Combine(ws, name);
        Git.Run(repo, "worktree", "add", "-q", "--detach", worktree);
        var gitFile = Path.Combine(worktree, ".git");
        var entry = RepoScan.ReadWorktreeEntry(gitFile)!;
        File.CreateSymbolicLink(Path.Combine(links, name), entry);
        File.WriteAllText(gitFile, $"gitdir: {Path.Combine(links, name)}\n");
        return worktree;
    }

    [Fact]
    public void AGitdirThroughOneSymlinkOutsideTheProject_Resolves_NamingTheSymlink()
    {
        using var t = new TempDir();
        var (ws, main, links) = Workspace(t, "a");
        var gitFile = Path.Combine(ws, "a", ".git");

        var worktree = RepoScan.ResolveLinkedWorktree(gitFile, Path.Combine(ws, "a"));

        Assert.NotNull(worktree);
        Assert.Equal(Path.Combine(main, "a", ".git"), worktree.CommonDir);
        Assert.Equal(Path.Combine(main, "a", ".git", "worktrees", "a"), worktree.Entry);
        Assert.Equal(Path.Combine(links, "a"), worktree.Link);
        Assert.Equal(File.ReadAllText(gitFile), worktree.Content);
        Assert.Equal("a", worktree.EntryName);
        // The project check takes it, and keys it by its main checkout.
        var project = Project.Resolve(Path.Combine(ws, "a"), t.Host());
        Assert.Equal(Path.Combine(main, "a", ".git"), project.CommonGitDir);
        Assert.Equal(Project.ComputeKey(Path.Combine(main, "a")), project.Key);
        Assert.True(project.IsWorktree);
        // The strict check of the project's own repo's worktrees doesn't.
        Assert.Null(RepoScan.ResolveWorktree(gitFile));
    }

    [Fact]
    public void APlainLinkedWorktreeResolves_WithNoSymlink()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        var wt = Path.Combine(t.Path, "wt");
        Git.Run(repo, "worktree", "add", "-q", wt);

        var worktree = RepoScan.ResolveLinkedWorktree(Path.Combine(wt, ".git"), wt);

        Assert.NotNull(worktree);
        Assert.Null(worktree.Link);
        Assert.Equal(Path.Combine(repo, ".git"), worktree.CommonDir);
    }

    [Fact]
    public void ASymlinkTheAgentCouldRepoint_OrMoreThanOne_IsRefused()
    {
        using var t = new TempDir();
        var (ws, main, links) = Workspace(t, "a", "b", "c", "d");
        var entryOf = (string name) => Path.Combine(main, name, ".git", "worktrees", name);
        // a: the symlink is inside the project.
        File.CreateSymbolicLink(Path.Combine(ws, "a", "link"), entryOf("a"));
        File.WriteAllText(Path.Combine(ws, "a", ".git"), $"gitdir: {Path.Combine(ws, "a", "link")}\n");
        // b: a symlink to the symlink.
        File.CreateSymbolicLink(Path.Combine(links, "b2"), Path.Combine(links, "b"));
        File.WriteAllText(Path.Combine(ws, "b", ".git"), $"gitdir: {Path.Combine(links, "b2")}\n");
        // c: the directory holding the symlink is reached through another.
        Directory.CreateSymbolicLink(Path.Combine(t.Path, "ws", "linked"), links);
        File.WriteAllText(Path.Combine(ws, "c", ".git"), $"gitdir: {Path.Combine(t.Path, "ws", "linked", "c")}\n");
        // d: its entry's gitdir file doesn't lead back.
        File.WriteAllText(Path.Combine(entryOf("d"), "gitdir"), Path.Combine(t.Path, "elsewhere", ".git") + "\n");

        foreach (var name in new[] { "a", "b", "c", "d" })
            Assert.Null(RepoScan.ResolveLinkedWorktree(Path.Combine(ws, name, ".git"), ws));
        // The symlink's directory may not hold the project either.
        Assert.Null(RepoScan.ResolveLinkedWorktree(Path.Combine(ws, "a", ".git"), Path.Combine(ws, "a")));
    }

    [Fact]
    public void ADotDotAfterANameInTheGitdirOrTheLinksTarget_IsRefused()
    {
        using var t = new TempDir();
        var (ws, main, links) = Workspace(t, "a", "b", "c");
        var entryOf = (string name) => Path.Combine(main, name, ".git", "worktrees", name);
        // Through a symlink in the project, s, whose target the agent could change after the check: the path's real
        // path and its text with ".." taken as text name the same entry.
        string ThroughProjectLink(string name)
        {
            Directory.CreateDirectory(Path.Combine(ws, name, "x"));
            Directory.CreateSymbolicLink(Path.Combine(ws, name, "s"), Path.Combine(ws, name, "x"));
            return Path.Combine(ws, name, "s", "..", "..", "..", "..", "main", name, ".git", "worktrees", name);
        }
        // a: in the .git file's gitdir.
        File.WriteAllText(Path.Combine(ws, "a", ".git"), $"gitdir: {ThroughProjectLink("a")}\n");
        // b: in the target of the symlink outside the project.
        File.Delete(Path.Combine(links, "b"));
        File.CreateSymbolicLink(Path.Combine(links, "b"), ThroughProjectLink("b"));
        // c: a "." after a name.
        var dotted = Path.Combine(main, "c", ".git", ".", "worktrees", "c");
        File.WriteAllText(Path.Combine(ws, "c", ".git"), $"gitdir: {dotted}\n");

        foreach (var name in new[] { "a", "b", "c" })
        {
            Assert.Equal(entryOf(name), Native.RealPath(ReadGitdir(Path.Combine(ws, name, ".git"))));
            Assert.Null(RepoScan.ResolveLinkedWorktree(Path.Combine(ws, name, ".git"), ws));
        }
        // A relative gitdir may start with "..": the .git file's own directory is real.
        var relative = Path.GetRelativePath(Path.Combine(ws, "c"), entryOf("c"));
        Assert.StartsWith("..", relative);
        File.WriteAllText(Path.Combine(ws, "c", ".git"), $"gitdir: {relative}\n");
        Assert.NotNull(RepoScan.ResolveLinkedWorktree(Path.Combine(ws, "c", ".git"), ws));
    }

    private static string ReadGitdir(string gitFile)
    {
        var gitdir = File.ReadAllText(gitFile)["gitdir: ".Length..].TrimEnd('\n');
        return Path.IsPathRooted(gitdir) ? gitdir : Path.Combine(Path.GetDirectoryName(gitFile)!, gitdir);
    }

    [Fact]
    public void AFolderOfLinkedWorktreesOfReposOutsideIt_IsLeftToTheFilter_AndOtherGitFilesAreRefused()
    {
        using var t = new TempDir();
        var (ws, _, _) = Workspace(t, "a", "b");
        Git.Repo(Path.Combine(ws, "clone"));

        var start = RepoGuard.CheckAtStart(ws);

        Assert.Equal([Path.Combine(ws, "a", ".git"), Path.Combine(ws, "b", ".git")],
            start.Worktrees.Select(worktree => worktree.GitFile));
        Assert.Equal([Path.Combine(ws, "clone", ".git")], start.Clones.Select(clone => clone.Path));

        // A worktree of a clone inside the project, whose common dir is inside it, isn't served.
        Git.Run(Path.Combine(ws, "clone"), "worktree", "add", "-q", "--detach", Path.Combine(ws, "inner"));
        var message = Assert.Throws<PenException>(() => RepoGuard.CheckAtStart(ws)).Text();
        Assert.Contains("inner", message);
        Assert.Contains("or a linked worktree of a repo outside the project", message);
    }

    [Fact]
    public void AWorktreeOfABareRepoOutside_IsRefused()
    {
        using var t = new TempDir();
        var source = Git.Repo(t.Sub("source"));
        var bare = Path.Combine(t.Path, "bare.git");
        Git.Run(t.Path, "clone", "-q", "--bare", source, bare);
        var ws = t.Sub("ws");
        Git.Run(bare, "worktree", "add", "-q", "--detach", Path.Combine(ws, "a"));

        Assert.Contains("a (a .git file", Assert.Throws<PenException>(() => RepoGuard.CheckAtStart(ws)).Text());
    }

    [Fact]
    public void PlansACommonDirOnceForItsWorktrees_AndTheSymlinksTheirGitFilesGoThrough()
    {
        using var t = new TempDir();
        var (ws, main, links) = Workspace(t, "a", "b");
        AddLinked(Path.Combine(main, "a"), ws, links, "a-2");
        var start = RepoGuard.CheckAtStart(ws);

        var plan = WorktreeExports.Plan(ws, own: null, start.Worktrees, NoGitlinks);

        Assert.Equal(["a-2/.git", "a/.git", "b/.git"], plan.Worktrees.Select(worktree => worktree.RelativeGitFile));
        Assert.Collection(plan.CommonDirs,
            common =>
            {
                Assert.Equal(Path.Combine(main, "a", ".git"), common.Dir.Path);
                Assert.Equal(["a", "a-2"], common.Entries);
            },
            common =>
            {
                Assert.Equal(Path.Combine(main, "b", ".git"), common.Dir.Path);
                Assert.Equal(["b"], common.Entries);
            });
        var linkDir = Assert.Single(plan.LinkDirs);
        Assert.Equal(links, linkDir.Path);
        Assert.Equal(
            [("a", Path.Combine(main, "a", ".git", "worktrees", "a")),
                ("a-2", Path.Combine(main, "a", ".git", "worktrees", "a-2")),
                ("b", Path.Combine(main, "b", ".git", "worktrees", "b"))],
            linkDir.Links.Select(link => (link.Name, link.Target)));
        plan.ThrowIfChanged();
    }

    /// <summary>
    /// A common dir outside the project on an overlay file system is refused, as is one where that can't be told:
    /// copying a directory up from a lower layer gives it another birth time, so its pin would stop matching
    /// mid-session. One the probe finds elsewhere is served.
    /// </summary>
    [Theory]
    [InlineData(true, "is on an overlay file system")]
    [InlineData(null, "pen can't tell isn't on an overlay file system")]
    [InlineData(false, null)]
    public void RefusesACommonDirOnAnOverlayFileSystem_OrWhereThatCantBeTold(bool? onOverlay, string? expected)
    {
        using var t = new TempDir();
        var (ws, main, _) = Workspace(t, "a");
        var common = Path.Combine(main, "a", ".git");
        var worktrees = RepoGuard.CheckAtStart(ws).Worktrees;
        List<string> probed = [];
        WorktreeExports Plan() =>
            WorktreeExports.Plan(ws, own: null, worktrees, NoGitlinks, path => { probed.Add(path); return onOverlay; });

        if (expected is null)
        {
            Assert.Equal([common], Plan().CommonDirs.Select(served => served.Dir.Path));
        }
        else
        {
            var message = Assert.Throws<PenException>(Plan).Text();
            Assert.Contains($"the linked worktree a has a repo whose git dir {common} {expected}", message);
            Assert.Contains("hint: run pen in that repo's own checkout instead", message);
        }
        Assert.Equal([common], probed);
    }

    [Fact]
    public void RefusesAWorktreeWithSubmodulesInAFolder_AndOneInsideASubmodulesCheckout()
    {
        using var t = new TempDir();
        var (ws, main, _) = Workspace(t, "a");
        var library = Git.Repo(t.Sub("lib"));
        Git.Run(Path.Combine(ws, "a"), "-c", "protocol.file.allow=always", "submodule", "add", "-q", library, "sub");
        // Checked out, its .git file leads to a repo the start doesn't take for one of the project's.
        Assert.Contains("a/sub (a .git file", Assert.Throws<PenException>(() => RepoGuard.CheckAtStart(ws)).Text());

        Git.Run(Path.Combine(ws, "a"), "submodule", "deinit", "-q", "-f", "sub");
        var start = RepoGuard.CheckAtStart(ws);
        var message = Assert.Throws<PenException>(
            () => WorktreeExports.Plan(ws, own: null, start.Worktrees, NoGitlinks)).Text();
        Assert.Contains("the linked worktree a has submodules", message);

        Git.Run(Path.Combine(ws, "a"), "rm", "-q", "-f", "sub");
        Directory.Delete(Path.Combine(main, "a", ".git", "worktrees", "a", "modules"), recursive: true);
        Assert.Contains("inside the submodule a's checkout", Assert.Throws<PenException>(
            () => WorktreeExports.Plan(ws, own: null, start.Worktrees, new HashSet<string>(["a"]))).Text());
    }

    [Fact]
    public void RefusesToStartWhenAGitFileChangedSinceThePlan()
    {
        using var t = new TempDir();
        var (ws, main, _) = Workspace(t, "a");
        var plan = WorktreeExports.Plan(ws, own: null, RepoGuard.CheckAtStart(ws).Worktrees, NoGitlinks);

        var entry = Path.Combine(main, "a", ".git", "worktrees", "a");
        File.WriteAllText(Path.Combine(ws, "a", ".git"), $"gitdir: {entry}\n");

        Assert.Contains("a/.git, the .git file of a linked worktree this session serves, changed",
            Assert.Throws<PenException>(plan.ThrowIfChanged).Text());
    }

    [Fact]
    public void AFolderOfWorktreesIsServedByItsCommonDirs_WithTheirGitFilesKeptAsTheyAre()
    {
        using var t = new TempDir();
        var (ws, main, links) = Workspace(t, "a", "b");
        var project = Project.Resolve(ws, t.Host());
        var worktrees = WorktreeExports.Plan(ws, own: null, RepoGuard.CheckAtStart(ws).Worktrees, NoGitlinks);

        var plan = ProxyFilePlan.For(project, worktrees: worktrees);

        string[] commons = [Path.Combine(main, "a", ".git"), Path.Combine(main, "b", ".git")];
        Assert.Null(plan.FilterRoot);
        Assert.Equal(commons, plan.FilterRoots);
        Assert.Empty(plan.ServedInTree);
        Assert.Equal(commons.Select(common => new Mount(common, ReadOnly: false)), plan.ProxyMounts);
        Assert.All(plan.ToGitFilterSettings()!.Exports, export =>
            Assert.Equal((true, false), (export.Pinned, export.MainWorktree)));
        Assert.Equal([["a"], ["b"]], plan.ToGitFilterSettings()!.Exports.Select(export => export.Worktrees));
        Assert.Equal(
            [new ProxyConfigFile.KeptFileSettings("a/.git", $"gitdir: {links}/a\n"),
                new ProxyConfigFile.KeptFileSettings("b/.git", $"gitdir: {links}/b\n")],
            plan.ToWatcherSettings().KeptFiles);
        // As proxy.json has them.
        var json = JsonSerializer.Serialize(plan.ToGitFilterSettings()!, ProxyConfigJson.Default.GitFilterSettings);
        Assert.Contains("\"MainWorktree\": false", json);
        Assert.DoesNotContain("\"Worktrees\": null", json);
    }

    /// <summary>
    /// In a session without Docker-in-Docker, the watcher and the session's end keep a worktree host Git adds of a
    /// served repo: the proxy gets the common dirs and the directory of symlinks, bound read-only from the host, and the
    /// session records them.
    /// </summary>
    [Fact]
    public void AFolderOfWorktreesTellsWhereAWorktreeHostGitAddsMayLead()
    {
        using var t = new TempDir();
        var (ws, main, links) = Workspace(t, "a", "b");
        var project = Project.Resolve(ws, t.Host());
        var worktrees = WorktreeExports.Plan(ws, own: null, RepoGuard.CheckAtStart(ws).Worktrees, NoGitlinks);

        var plan = ProxyFilePlan.For(project, worktrees: worktrees) with { HostWorktrees = worktrees.HostWorktreeDirs };

        string[] commons = [Path.Combine(main, "a", ".git"), Path.Combine(main, "b", ".git")];
        Assert.Equal(commons, worktrees.HostWorktreeDirs.CommonDirs);
        Assert.Equal([links], worktrees.HostWorktreeDirs.LinkDirs);
        Assert.Equal(
            [.. commons.Select(common => new Mount(common, ReadOnly: false)), new Mount(links, ReadOnly: true)],
            plan.ProxyMounts);
        Assert.Equal(commons, plan.ToWatcherSettings().CommonDirs);
        Assert.Equal([links], plan.ToWatcherSettings().LinkDirs);
        var session = new SessionDir("k", t.Sub("session"));
        session.WriteHostWorktreeDirs(plan.HostWorktrees);
        var read = session.ReadHostWorktreeDirs();
        Assert.Equal(commons, read.CommonDirs);
        Assert.Equal([links], read.LinkDirs);
        Assert.Empty(new SessionDir("k", t.Sub("none")).ReadHostWorktreeDirs().CommonDirs);
    }

    [Fact]
    public void TheAgentGetsTheFailClosedMountAtEachCommonDir_AndTheCopiedSymlinks_WhileTheProxyBindsThemReadWrite()
    {
        using var t = new TempDir();
        var (ws, main, links) = Workspace(t, "a");
        var worktrees = WorktreeExports.Plan(ws, own: null, RepoGuard.CheckAtStart(ws).Worktrees, NoGitlinks);
        var plan = ProxyFilePlan.For(Project.Resolve(ws, t.Host()), worktrees: worktrees);
        var gitFile = Path.Combine(ws, "a", ".git");
        var common = Path.Combine(main, "a", ".git");
        var planner = new MountPlanner(ws, t.Sub("home"), [], [.. worktrees.Worktrees]);
        var mounts = planner.EnsureTargetsAndPlan();
        Assert.Contains(new Mount(gitFile, ReadOnly: true), mounts);

        var wiring = new ProxyFileWiring(
            plan, "/run/s1/git-closed", [new(links, ReadOnly: true, Source: "/run/s1/l/0")]);
        var agent = wiring.SelectAgentMounts(mounts);
        var yaml = SessionCompose.GenerateOverride(mounts, readOnlyRoot: false, dind: null, ports: null, wiring);

        Assert.Contains(new Mount(common, ReadOnly: true, Source: "/run/s1/git-closed"), agent);
        Assert.Contains(new Mount(links, ReadOnly: true, Source: "/run/s1/l/0"), agent);
        Assert.Contains(new Mount(gitFile, ReadOnly: true), agent);
        using var document = JsonDocument.Parse(yaml);
        var proxy = document.RootElement.GetProperty("services").GetProperty("proxy").GetProperty("volumes");
        var bind = Assert.Single(proxy.EnumerateArray());
        Assert.Equal((common, common, false), (bind.GetProperty("source").GetString(), bind.GetProperty("target")
            .GetString(), bind.GetProperty("read_only").GetBoolean()));
        var filter = document.RootElement.GetProperty("services").GetProperty("agent").GetProperty("environment")
            .GetProperty(ProxyFilePlan.GitFilterVariable).GetString();
        Assert.Equal(common, filter);
    }

    [Fact]
    public void InADockerSession_ProxyDindBindsTheCommonDirsReadOnly_AndMountsItsFilterReadOnlyThere()
    {
        using var t = new TempDir();
        var (ws, main, links) = Workspace(t, "a");
        var worktrees = WorktreeExports.Plan(ws, own: null, RepoGuard.CheckAtStart(ws).Worktrees, NoGitlinks);
        var plan = ProxyFilePlan.For(Project.Resolve(ws, t.Host()), worktrees: worktrees);
        var common = Path.Combine(main, "a", ".git");
        var mounts = new MountPlanner(ws, t.Sub("home"), [], [.. worktrees.Worktrees]).EnsureTargetsAndPlan();
        var wiring = new ProxyFileWiring(
            plan, "/run/s1/git-closed", [new(links, ReadOnly: true, Source: "/run/s1/l/0")]);

        var yaml = SessionCompose.GenerateOverride(mounts, readOnlyRoot: false, dind: new("x-dind", "dind-0011aabb"),
            ports: null, wiring);

        using var document = JsonDocument.Parse(yaml);
        var services = document.RootElement.GetProperty("services");
        var proxy = Assert.Single(services.GetProperty("proxy").GetProperty("volumes").EnumerateArray());
        var proxyDind = Assert.Single(services.GetProperty("proxy-dind").GetProperty("volumes").EnumerateArray());
        Assert.False(proxy.GetProperty("read_only").GetBoolean());
        Assert.Equal((common, true),
            (proxyDind.GetProperty("source").GetString(), proxyDind.GetProperty("read_only").GetBoolean()));
        Assert.Null(Assert.Single(plan.ToGitFilterSettings()!.Exports).ReadOnly);
        Assert.True(Assert.Single(plan.ToGitFilterSettings(forDind: true)!.Exports).ReadOnly);
    }

    [Fact]
    public void ACommonDirsIncludeIntoTheProjectIsReadOnly_AndOneInsideTheCommonDirIsRefused()
    {
        using var t = new TempDir();
        var (ws, main, _) = Workspace(t, "a");
        File.WriteAllText(Path.Combine(ws, "shared.cfg"), "[alias]\n\tst = status\n");
        Git.Run(Path.Combine(main, "a"), "config", "include.path", Path.Combine(ws, "shared.cfg"));
        var worktrees = WorktreeExports.Plan(ws, own: null, RepoGuard.CheckAtStart(ws).Worktrees, NoGitlinks);

        var mounts = new MountPlanner(ws, t.Sub("home"), [], [.. worktrees.Worktrees], checkedAtEnd: true)
            .EnsureTargetsAndPlan();
        Assert.Contains(new Mount(Path.Combine(ws, "shared.cfg"), ReadOnly: true, Verify: true), mounts);
        // A session without Docker-in-Docker, whose end puts nothing back, refuses it.
        Assert.Contains("includes shared.cfg, in the project, where the agent could replace it",
            Assert.Throws<PenException>(
                () => new MountPlanner(ws, t.Sub("home3"), [], [.. worktrees.Worktrees]).EnsureTargetsAndPlan()).Text());

        File.WriteAllText(Path.Combine(main, "a", ".git", "extra.cfg"), "");
        Git.Run(Path.Combine(main, "a"), "config", "--add", "include.path", "extra.cfg");
        var message = Assert.Throws<PenException>(
            () => new MountPlanner(ws, t.Sub("home2"), [], [.. worktrees.Worktrees], checkedAtEnd: true)
                .EnsureTargetsAndPlan()).Text();
        Assert.Contains("of a linked worktree's repo, and pen can't keep it read-only there", message);
    }

    [Fact]
    public void ARepos_HooksPathInsideItsWorktree_Warns_NamingTheWorktree()
    {
        using var t = new TempDir();
        var (ws, main, _) = Workspace(t, "a", "b");
        File.AppendAllText(Path.Combine(main, "b", ".git", "config"), "[core]\n\thooksPath = .husky\n");
        var project = Project.Resolve(ws, t.Host(t.Sub("home")));
        var worktrees = WorktreeExports.Plan(ws, own: null, RepoGuard.CheckAtStart(ws).Worktrees, NoGitlinks);
        List<string> warnings = [];

        HooksPath.WarnIfWritableInWorktrees(project,
            [.. worktrees.Worktrees.Select(worktree => (Path.GetDirectoryName(worktree.GitFile)!, worktree.CommonDir))],
            t.Host(t.Sub("home")), warnings.Add, name => name == "GIT_CONFIG_NOSYSTEM" ? "1" : null);

        var warning = Assert.Single(warnings);
        Assert.StartsWith("in the linked worktree b: ", warning);
        Assert.Contains("core.hooksPath", warning);
    }

    [Theory]
    [InlineData("/tmp/r/.git", "/tmp")]
    [InlineData("/var/tmp/r/.git", "/var/tmp")]
    [InlineData("/home/agent/r/.git", "/home/agent")]
    [InlineData("/run/user/1000/r/.git", "/run")]
    [InlineData("/home/user/r/.git", null)]
    [InlineData("/private/tmp/r/.git", null)]
    [InlineData("/tmpdir/r/.git", null)]
    public void FindsACommonDirUnderADirectoryTheContainerHasOfItsOwn(string path, string? expected) =>
        Assert.Equal(expected, WorktreeExports.FindContainerDir(path));

    [Fact]
    public void AMainCheckoutsEntriesOfWorktreesInsideIt_AreFound_AndNoOthers()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Run(repo, "worktree", "add", "-q", ".claude/worktrees/in");
        Git.Run(repo, "worktree", "add", "-q", Path.Combine(t.Path, "out"));
        Git.Run(repo, "worktree", "add", "-q", ".claude/worktrees/gone");
        Directory.Delete(Path.Combine(repo, ".claude", "worktrees", "gone"), recursive: true);
        var project = Project.Resolve(repo, t.Host());

        var entries = ProxyFilePlan.FindEntriesInside(repo, project.GitDir);

        Assert.Equal([("in", Path.Combine(repo, ".claude", "worktrees", "in"))], entries);
        var plan = ProxyFilePlan.For(project, entries: [.. entries.Select(entry => entry.Name)]);
        Assert.Equal(["in"], Assert.Single(plan.ToGitFilterSettings()!.Exports).Worktrees);
    }

    [Fact]
    public void TheEndCheckLeavesAServedWorktreesGitFile_OnlyWhileItHoldsWhatItHeld()
    {
        using var t = new TempDir();
        var (ws, main, _) = Workspace(t, "a", "b");
        var worktrees = WorktreeExports.Plan(ws, own: null, RepoGuard.CheckAtStart(ws).Worktrees, NoGitlinks);
        var session = new SessionDir("pen-ws-00000000", t.Sub("runtime", "sessions", "s1"));
        session.WriteServedWorktrees(worktrees.Worktrees);
        Assert.Equal(2, session.ReadServedWorktrees().Count);
        var entry = Path.Combine(main, "b", ".git", "worktrees", "b");
        File.WriteAllText(Path.Combine(ws, "b", ".git"), $"gitdir: {entry}\n");

        var result = GitCheck.RunAtSessionEnd(ws, session);

        Assert.True(File.Exists(Path.Combine(ws, "a", ".git")));
        Assert.False(File.Exists(Path.Combine(ws, "b", ".git")));
        Assert.Null(result.Failure);
    }

    /// <summary>Starts a docker session's record of a folder of worktrees of <paramref name="repos"/>: the worktrees'
    /// .git files, and what could make git run a program in each common dir.</summary>
    /// <returns>The folder, the main repos' dir and the session.</returns>
    private static (string Ws, string Main, SessionDir Session) DockerSession(TempDir t, params string[] repos)
    {
        var (ws, main, _) = Workspace(t, repos);
        var worktrees = WorktreeExports.Plan(ws, own: null, RepoGuard.CheckAtStart(ws).Worktrees, NoGitlinks);
        var session = new SessionDir("pen-ws-00000000", t.Sub("runtime", "sessions", "s1"));
        File.WriteAllText(session.DockerMarker, "");
        session.WriteServedWorktrees(worktrees.Worktrees);
        session.WriteServedCommonDirs(t.Sub("home"), worktrees.CommonDirs.Select(common => common.Dir.Path));
        return (ws, main, session);
    }

    [Fact]
    public void TheDockerEndCheckMovesAsideAHookPlantedInACommonDir_AndReportsASettingThatRunsAProgram()
    {
        using var t = new TempDir();
        var (ws, main, session) = DockerSession(t, "a", "b");
        var common = Path.Combine(main, "a", ".git");
        var hook = Path.Combine(common, "hooks", "post-checkout");
        File.WriteAllText(hook, "#!/bin/sh\ntouch pwned\n");
        File.SetUnixFileMode(hook, (UnixFileMode)0b111_101_101);
        var config = Path.Combine(common, "config");
        File.AppendAllText(config, "[core]\n\tfsmonitor = touch pwned\n");
        var planted = File.ReadAllText(config);

        var result = GitCheck.RunAtSessionEnd(ws, session);

        Assert.False(File.Exists(hook));
        Assert.Equal(hook, Assert.Single(result.Moved).From);
        // Reported against the repo, not the project, whose own check passed.
        Assert.Null(result.Failure);
        var repo = Assert.Single(result.OutsideRepos);
        Assert.Equal(common, repo.GitDir);
        Assert.Equal(["config sets core.fsmonitor"], repo.Findings);
        // A setting is reported, never taken out of the user's config.
        Assert.Equal(planted, File.ReadAllText(config));
    }

    /// <summary>
    /// A docker session's end whose check finds only a setting in a repo outside the project reports it and gives no
    /// reminder, but doesn't keep the session pending: that's what it found, not where it couldn't look, and checking
    /// again would only report it again.
    /// </summary>
    [Fact]
    public void ADockerEndThatFindsOnlyASettingOutsideTheProject_ClosesTheSession_WithoutPending()
    {
        using var t = new TempDir();
        var (ws, main, session) = DockerSession(t, "a");
        File.AppendAllText(Path.Combine(main, "a", ".git", "config"), "[core]\n\tfsmonitor = touch pwned\n");
        File.WriteAllText(session.ComposeFile, "stack");
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={ws}\n");
        using var docker = new FakeDocker(t, """case "$1" in rm|compose) exit 0 ;; *) exit 99 ;; esac""" + "\n");
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        SessionEndResult result;
        try { result = SessionTeardown.End(session, TimeProvider.System); }
        finally { Console.SetError(stderr); }

        Assert.False(result.CheckFinished);
        Assert.False(result.EndCheckPending);
        Assert.Null(result.ReminderDir);
        Assert.Contains("config sets core.fsmonitor", captured.ToString());
        Assert.DoesNotContain("is retained", captured.ToString());
        Assert.False(session.IsOpen());
        Assert.False(File.Exists(session.EndCheckPendingMarker));
    }

    [Fact]
    public void TheDockerEndCheckLeavesWhatHostGitChangedInACommonDir_AndWhatWasThereAtTheStart()
    {
        using var t = new TempDir();
        var (ws, main, _) = Workspace(t, "a");
        var common = Path.Combine(main, "a", ".git");
        // Already there at the start: a hook of the user's, and settings that run programs.
        var own = Path.Combine(common, "hooks", "pre-commit");
        File.WriteAllText(own, "#!/bin/sh\nexit 0\n");
        Git.Run(Path.Combine(main, "a"), "config", "alias.st", "!git status");
        var worktrees = WorktreeExports.Plan(ws, own: null, RepoGuard.CheckAtStart(ws).Worktrees, NoGitlinks);
        var session = new SessionDir("pen-ws-00000000", t.Sub("runtime", "sessions", "s1"));
        File.WriteAllText(session.DockerMarker, "");
        session.WriteServedWorktrees(worktrees.Worktrees);
        session.WriteServedCommonDirs(t.Sub("home"), [common]);
        // Host Git during the session: an upstream, a remote, a new worktree with a config.worktree as Git copies it.
        Git.Run(Path.Combine(main, "a"), "config", "branch.main.remote", "origin");
        Git.Run(Path.Combine(main, "a"), "remote", "add", "upstream", "https://example.invalid/a.git");
        Git.Run(Path.Combine(main, "a"), "worktree", "add", "-q", "--detach", t.Sub("elsewhere", "x"));
        File.WriteAllText(Path.Combine(common, "hooks", "pre-push.sample"), "#!/bin/sh\n");
        var config = File.ReadAllText(Path.Combine(common, "config"));

        var result = GitCheck.RunAtSessionEnd(ws, session);

        Assert.Null(result.Failure);
        Assert.Empty(result.OutsideRepos);
        Assert.Empty(result.Moved);
        Assert.True(File.Exists(own));
        Assert.Equal(config, File.ReadAllText(Path.Combine(common, "config")));
        Assert.True(File.Exists(Path.Combine(common, "worktrees", "x", "commondir")));
    }

    [Fact]
    public void TheDockerEndCheckMovesAsideAChangedHookAndARepointedCommondir_AndReportsAnIncludedFilesSetting()
    {
        using var t = new TempDir();
        var (ws, main, _) = Workspace(t, "a");
        var common = Path.Combine(main, "a", ".git");
        var own = Path.Combine(common, "hooks", "pre-commit");
        File.WriteAllText(own, "#!/bin/sh\nexit 0\n");
        var extra = Path.Combine(common, "extra.cfg");
        File.WriteAllText(extra, "[user]\n\tname = me\n");
        Git.Run(Path.Combine(main, "a"), "config", "include.path", "extra.cfg");
        var worktrees = WorktreeExports.Plan(ws, own: null, RepoGuard.CheckAtStart(ws).Worktrees, NoGitlinks);
        var session = new SessionDir("pen-ws-00000000", t.Sub("runtime", "sessions", "s1"));
        File.WriteAllText(session.DockerMarker, "");
        session.WriteServedWorktrees(worktrees.Worktrees);
        session.WriteServedCommonDirs(t.Sub("home"), [common]);
        File.AppendAllText(own, "touch pwned\n");
        File.AppendAllText(extra, "[core]\n\tpager = touch pwned\n");
        var commondir = Path.Combine(common, "worktrees", "a", "commondir");
        File.WriteAllText(commondir, t.Sub("evil") + "\n");

        var result = GitCheck.RunAtSessionEnd(ws, session);

        Assert.Equal([own, commondir], result.Moved.Select(moved => moved.From).Order(StringComparer.Ordinal));
        Assert.Equal(["extra.cfg sets core.pager"], Assert.Single(result.OutsideRepos).Findings);
    }

    [Fact]
    public void TheDockerEndCheckReportsAConfigItCantParse_AndAWorktreesConfigWorktreesNewSetting()
    {
        using var t = new TempDir();
        var (ws, main, session) = DockerSession(t, "a");
        var common = Path.Combine(main, "a", ".git");
        File.AppendAllText(Path.Combine(common, "config"), "[core\n");
        var worktreeConfig = Path.Combine(common, "worktrees", "a", "config.worktree");
        File.WriteAllText(worktreeConfig, "[alias]\n\tst = !touch pwned\n");

        var result = GitCheck.RunAtSessionEnd(ws, session);

        var findings = Assert.Single(result.OutsideRepos).Findings;
        Assert.Contains("config can't be read or parsed as git config, so pen can't tell what was added to it", findings);
        Assert.Contains("worktrees/a/config.worktree sets alias.st", findings);
    }

    [Fact]
    public void TheDockerEndCheckChecksTheCommonDirs_EvenWhenItCantEnterTheProject()
    {
        using var t = new TempDir();
        var (ws, main, session) = DockerSession(t, "a", "b");
        var hook = Path.Combine(main, "a", ".git", "hooks", "post-checkout");
        File.WriteAllText(hook, "#!/bin/sh\ntouch pwned\n");
        File.AppendAllText(Path.Combine(main, "b", ".git", "config"), "[core]\n\tfsmonitor = touch pwned\n");
        File.SetUnixFileMode(ws, UnixFileMode.None);
        try
        {
            var result = GitCheck.RunAtSessionEnd(ws, session);

            Assert.Contains("pen can't enter", result.Failure);
            Assert.False(File.Exists(hook));
            Assert.Contains(result.Moved, moved => moved.From == hook);
            var repo = Assert.Single(result.OutsideRepos);
            Assert.Equal(Path.Combine(main, "b", ".git"), repo.GitDir);
            Assert.Equal(["config sets core.fsmonitor"], repo.Findings);
        }
        finally
        {
            File.SetUnixFileMode(ws, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void TheDockerEndCheckNamesACommonDirThatsGone()
    {
        using var t = new TempDir();
        var (ws, main, session) = DockerSession(t, "a");
        var common = Path.Combine(main, "a", ".git");
        Directory.Move(common, common + "2");

        var result = GitCheck.RunAtSessionEnd(ws, session);

        var repo = Assert.Single(result.OutsideRepos);
        Assert.Equal(common, repo.GitDir);
        Assert.Contains("isn't there any more or can't be reached", Assert.Single(repo.Findings));
    }

    [Fact]
    public void TheDockerEndCheckReportsACoreWorktreeAddedToACommonDir_ButNotOneThereAtTheStart()
    {
        using var t = new TempDir();
        var (ws, main, _) = Workspace(t, "a", "b");
        var kept = Path.Combine(main, "b", ".git");
        File.AppendAllText(Path.Combine(kept, "config"), "[core]\n\tworktree = ../elsewhere\n");
        var worktrees = WorktreeExports.Plan(ws, own: null, RepoGuard.CheckAtStart(ws).Worktrees, NoGitlinks);
        var session = new SessionDir("pen-ws-00000000", t.Sub("runtime", "sessions", "s1"));
        File.WriteAllText(session.DockerMarker, "");
        session.WriteServedWorktrees(worktrees.Worktrees);
        session.WriteServedCommonDirs(t.Sub("home"), worktrees.CommonDirs.Select(common => common.Dir.Path));
        var planted = Path.Combine(main, "a", ".git");
        File.AppendAllText(Path.Combine(planted, "config"), $"[core]\n\tworktree = {t.Sub("evil")}\n");

        var result = GitCheck.RunAtSessionEnd(ws, session);

        var repo = Assert.Single(result.OutsideRepos);
        Assert.Equal(planted, repo.GitDir);
        Assert.Equal(["config sets core.worktree"], repo.Findings);
    }

    [Theory]
    [InlineData("branch", "main", "merge", true)]
    [InlineData("branch", "main", "mergeoptions", false)]
    [InlineData("remote", "origin", "url", true)]
    [InlineData("remote", "origin", "uploadpack", false)]
    [InlineData("submodule", "lib", "url", true)]
    [InlineData("submodule", "lib", "update", false)]
    [InlineData("core", null, "repositoryformatversion", true)]
    [InlineData("core", null, "fsmonitor", false)]
    [InlineData("core", null, "hookspath", false)]
    [InlineData("extensions", null, "worktreeconfig", true)]
    [InlineData("alias", null, "st", false)]
    [InlineData("include", null, "path", false)]
    [InlineData("filter", "lfs", "smudge", false)]
    [InlineData("core", null, "worktree", false)]
    public void OnlySettingsGitWritesInEverydayUse_AreLeftOut(string section, string? sub, string key, bool everyday) =>
        Assert.Equal(everyday, CommonDirScan.IsEveryday(new(section, sub, key, "x"), inModule: false));

    [Fact]
    public void CoreWorktreeIsEverydayOnlyInASubmodulesRepo() =>
        Assert.True(CommonDirScan.IsEveryday(new("core", null, "worktree", "../../../sub"), inModule: true));
}
