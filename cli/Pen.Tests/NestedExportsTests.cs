using Pen.Shared.Control;

namespace Pen.Tests;

/// <summary>
/// The repos cloned inside a project that a session's git filter serves: plain clones, found by the repo check at
/// the start, each checked as the project's own .git is and pinned by its device and inode until the mounts are
/// written; and the shapes refused with advice.
/// </summary>
public class NestedExportsTests
{
    /// <summary>An object ID for gitlinks that point at nothing in particular.</summary>
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    private static HashSet<string> NoGitlinks => new(StringComparer.Ordinal);

    /// <summary>Runs the start's repo check and plans the clones it leaves to the filter.</summary>
    private static NestedExports Plan(string dir, IReadOnlySet<string>? gitlinks = null) =>
        NestedExports.Plan(dir, RepoGuard.CheckAtStart(dir).Clones, gitlinks ?? NoGitlinks);

    private static string Refusal(string dir, IReadOnlySet<string>? gitlinks = null) =>
        Assert.Throws<PenException>(() => Plan(dir, gitlinks)).Text();

    [Fact]
    public void PlainClonesInARepo_NestedInEachOther_AreEachServed()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Repo(Path.Combine(repo, "vendor", "lib"));
        Git.Repo(Path.Combine(repo, "vendor", "lib", "deep", "inner"));

        var plan = Plan(repo);

        Assert.Equal(["vendor/lib/.git", "vendor/lib/deep/inner/.git"], plan.GitDirs.Select(dir => dir.RelativePath));
        Assert.All(plan.GitDirs, dir =>
        {
            Assert.Equal(Path.Combine(repo, dir.RelativePath), dir.Path);
            var status = Native.Stat(dir.Path, follow: false)!.Value;
            Assert.Equal((status.Device, status.Inode), (dir.Device, dir.Inode));
        });
        plan.ThrowIfChanged();
    }

    [Fact]
    public void AFolderOfSeventyClones_WithSymlinksIntoOne_IsServedWhole()
    {
        using var t = new TempDir();
        var workspace = t.Sub("workspace");
        for (var i = 0; i < 70; i++)
            Git.Run(workspace, "init", "-q", $"repo{i:00}");
        Git.Repo(Path.Combine(workspace, ".workspace"));
        Directory.CreateDirectory(Path.Combine(workspace, ".workspace", "docs"));
        File.WriteAllText(Path.Combine(workspace, ".workspace", "AGENTS.md"), "agents\n");
        File.CreateSymbolicLink(Path.Combine(workspace, "AGENTS.md"), ".workspace/AGENTS.md");
        Directory.CreateSymbolicLink(Path.Combine(workspace, "docs"), ".workspace/docs");
        var project = Project.Resolve(workspace, t.Host());

        var nested = Plan(workspace);
        ProxyFilePlan.RequireWithinCap(workspace, servesGitDir: false, submodules: 0, nested.GitDirs.Count);
        var plan = ProxyFilePlan.For(project, nested: nested);

        Assert.Equal(71, nested.GitDirs.Count);
        Assert.Null(plan.FilterRoot);
        Assert.Equal(71, plan.FilterRoots.Count);
        Assert.Contains(".workspace/.git", plan.Kept);
        var exports = plan.ToGitFilterSettings()!.Exports;
        Assert.All(exports, export => Assert.Equal((ProxyConfigFile.GitDirKind, true), (export.Kind, export.Pinned)));
        Assert.Equal(plan.FilterRoots, exports.Select(export => export.Root));
    }

    [Fact]
    public void ACloneWithSubmodulesOfItsOwn_IsRefused()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        var lib = Git.Repo(Path.Combine(repo, "lib"));
        Git.Run(lib, "update-index", "--add", "--cacheinfo", $"160000,{Commit},sub");

        var message = Refusal(repo);

        Assert.Contains("the nested repo lib has submodules of its own", message);
        Assert.Contains("hint: run pen in that repo instead", message);
    }

    [Fact]
    public void ACloneWithASubmoduleRepoInItsModules_IsRefused()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        var lib = Git.Repo(Path.Combine(repo, "lib"));
        Git.Run(lib, "init", "-q", "--bare", Path.Combine(lib, ".git", "modules", "sub"));

        Assert.Contains("the nested repo lib has submodules of its own", Refusal(repo));
    }

    [Fact]
    public void ACloneInsideASubmodulesCheckout_OrAtOne_IsRefused()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Run(repo, "init", "-q", "libs/a/x");
        Git.Run(repo, "init", "-q", "libs/b");

        var inside = Refusal(repo, new HashSet<string>(["libs/a"], StringComparer.Ordinal));
        Assert.Contains("the nested repo libs/a/x is inside the submodule libs/a's checkout", inside);
        Assert.Contains("hint: move it out of the submodule's checkout, or run pen in it instead", inside);
        var at = Refusal(repo, new HashSet<string>(["libs/b"], StringComparer.Ordinal));
        Assert.Contains("the nested repo libs/b is a submodule's checkout with a .git dir of its own", at);
        Assert.Contains("git submodule absorbgitdirs", at);
    }

    [Fact]
    public void ACloneGetsTheProjectsOwnGitDirChecks()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        var lib = Git.Repo(Path.Combine(repo, "lib"));

        File.WriteAllText(Path.Combine(lib, ".git", "commondir"), "/elsewhere\n");
        Assert.Contains("the nested repo lib has a commondir in its .git", Refusal(repo));
        File.Delete(Path.Combine(lib, ".git", "commondir"));

        Git.Run(repo, "init", "-q", "lib/.git/foo/bar");
        Assert.Contains("has repos in its .git where git keeps none", Refusal(repo));
        Directory.Delete(Path.Combine(lib, ".git", "foo"), recursive: true);

        Git.Run(lib, "config", "core.splitIndex", "true");
        Git.Run(lib, "update-index", "--split-index");
        Assert.Contains("pen can't read the submodules in lib/.git/index", Refusal(repo));
        Git.Run(lib, "update-index", "--no-split-index");
        Git.Run(lib, "config", "core.splitIndex", "false");

        Plan(repo);
    }

    [Fact]
    public void ACloneInDotPen_IsRefused()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Run(repo, "init", "-q", ".pen/tools");

        Assert.Contains("the nested repo .pen/tools is in .pen", Refusal(repo));
    }

    [Fact]
    public void ACloneTheHostReplaces_BeforeTheMountsAreWritten_StopsTheStart()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        var lib = Git.Repo(Path.Combine(repo, "vendor", "lib"));
        var plan = Plan(repo);

        // Moved away rather than removed, so the new .git can't be given the old one's inode.
        Directory.Move(lib, Path.Combine(t.Path, "old-lib"));
        Git.Repo(lib);

        var message = Assert.Throws<PenException>(plan.ThrowIfChanged).Text();
        Assert.Contains("vendor/lib/.git, which this session serves for a nested repo, is another directory now",
            message);
    }

    /// <summary>
    /// A clone whose .git is on an overlay file system is refused, as is one where that can't be told: copying a
    /// directory up from a lower layer gives it another birth time, so its pin would stop matching mid-session and the
    /// user's .git be moved aside.
    /// </summary>
    [Theory]
    [InlineData(true, "has its .git on an overlay file system")]
    [InlineData(null, "has a .git pen can't tell isn't on an overlay file system")]
    public void ACloneOnAnOverlayFileSystem_OrWhereThatCantBeTold_IsRefused(bool? onOverlay, string expected)
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        var lib = Git.Repo(Path.Combine(repo, "lib"));
        List<string> probed = [];

        var message = Assert.Throws<PenException>(() => NestedExports.Plan(repo, RepoGuard.CheckAtStart(repo).Clones,
            NoGitlinks, path => { probed.Add(path); return onOverlay; })).Text();

        Assert.Contains($"refusing to run in {repo}: the nested repo lib {expected}", message);
        Assert.Contains("hint: run pen in that repo instead", message);
        Assert.Equal([Path.Combine(lib, ".git")], probed);
    }

    /// <summary>
    /// A check with no session leaves a clone a session would refuse for its overlay file system, or for not being able
    /// to tell, where it is, as it does any other clone it wouldn't serve; one not on an overlay is kept.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(null, false)]
    public void ACheckWithNoSessionLeavesAClone_OnAnOverlayFileSystem_OrWhereThatCantBeTold(
        bool? onOverlay, bool kept)
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        var lib = Git.Repo(Path.Combine(repo, "lib"));
        List<string> probed = [];
        var choose = NestedExports.ChooseIn(repo, Path.Combine(repo, ".git"), path =>
        {
            probed.Add(path);
            return onOverlay;
        });

        var choice = choose(new(Path.Combine(lib, ".git"), NestedKind.GitDir));

        Assert.Equal(kept ? NestedChoice.Keep : NestedChoice.Leave, choice);
        Assert.Equal([Path.Combine(lib, ".git")], probed);
    }

    [Fact]
    public void ACloneNotOnAnOverlayFileSystem_IsServed()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Repo(Path.Combine(repo, "lib"));

        var plan = NestedExports.Plan(repo, RepoGuard.CheckAtStart(repo).Clones, NoGitlinks, _ => false);

        Assert.Equal(["lib/.git"], plan.GitDirs.Select(dir => dir.RelativePath));
    }

    [Fact]
    public void EachCloneIsPinnedByItsBirthTimeToo()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Repo(Path.Combine(repo, "vendor", "lib"));

        var pinned = Assert.Single(Plan(repo).GitDirs);

        var now = Native.Stat(pinned.Path, follow: false)!.Value;
        Assert.NotNull(pinned.BirthTime);
        Assert.Equal(now.BirthTime, pinned.BirthTime);
        Assert.True(pinned.IsSame(now));
        // What ext4 gives a .git made right after the old one is removed: its device and inode, but not its birth time.
        Assert.False(pinned.IsSame(now with { BirthTime = now.BirthTime + 1 }));
        Assert.False(pinned.IsSame(now with { BirthTime = null }));
    }

    [Fact]
    public void TheSessionEndCheckLeavesTheClonesTheSessionServed_ButNotOneReplacedOrMadeSince()
    {
        using var t = new TempDir();
        var workspace = t.Sub("workspace");
        var a = Git.Repo(Path.Combine(workspace, "a"));
        var b = Git.Repo(Path.Combine(workspace, "b"));
        var session = new SessionDir("key", t.Sub("runtime", "sessions", "s1"));
        session.WriteServedRepos(Plan(workspace).GitDirs);
        // Moved away rather than removed, so the new .git can't be given the old one's inode.
        Directory.Move(b, Path.Combine(t.Path, "old-b"));
        Git.Repo(b);
        var c = Git.Repo(Path.Combine(workspace, "c"));

        var check = GitCheck.RunAtSessionEnd(workspace, session);

        Assert.Null(check.Failure);
        Assert.True(Directory.Exists(Path.Combine(a, ".git")));
        Assert.False(Directory.Exists(Path.Combine(b, ".git")));
        Assert.False(Directory.Exists(Path.Combine(c, ".git")));
        Assert.Equal(2, check.Moved.Count);
    }

    [Fact]
    public void ADockerSessionsEndCheck_ChecksEachServedCloneItKeeps_AsTheProjectsOwnGitDir()
    {
        using var t = new TempDir();
        var workspace = t.Sub("workspace");
        var a = Git.Repo(Path.Combine(workspace, "a"));
        var b = Git.Repo(Path.Combine(workspace, "b"));
        var session = new SessionDir("key", t.Sub("runtime", "sessions", "s1"));
        session.WriteServedRepos(Plan(workspace).GitDirs);
        // What a container in dind could write through a non-recursive bind of the project.
        File.WriteAllText(Path.Combine(a, ".git", "commondir"), "../../b/.git\n");
        Git.Run(a, "init", "-q", ".git/planted");
        Directory.CreateDirectory(Path.Combine(b, ".git", "rebase-merge"));
        File.WriteAllText(Path.Combine(b, ".git", "rebase-merge", "msgnum"), "$(touch PWNED)\n");

        File.WriteAllText(session.DockerMarker, "");
        var check = GitCheck.RunAtSessionEnd(workspace, session);

        Assert.Null(check.Failure);
        Assert.True(Directory.Exists(Path.Combine(a, ".git")) && Directory.Exists(Path.Combine(b, ".git")));
        Assert.False(File.Exists(Path.Combine(a, ".git", "commondir")));
        Assert.False(Directory.Exists(Path.Combine(a, ".git", "planted", ".git")));
        Assert.False(File.Exists(Path.Combine(b, ".git", "rebase-merge", "msgnum")));
        Assert.Equal(3, check.Moved.Count);
    }

    [Fact]
    public void ADockerSessionsEndCheck_MovesAsideTheHooksMadeOrChangedInTheProjectsGitDirAndEachServedClones()
    {
        using var t = new TempDir();
        var project = Git.Repo(t.Sub("project"));
        var lib = Git.Repo(Path.Combine(project, "lib"));
        string[] gitDirs = [Path.Combine(project, ".git"), Path.Combine(lib, ".git")];
        var own = Path.Combine(gitDirs[0], "hooks", "pre-commit");
        File.WriteAllText(own, "#!/bin/sh\nexit 0\n");
        var changed = Path.Combine(gitDirs[1], "hooks", "pre-push");
        File.WriteAllText(changed, "#!/bin/sh\nexit 0\n");
        var session = new SessionDir("key", t.Sub("runtime", "sessions", "s1"));
        File.WriteAllText(session.StartedWithGit, gitDirs[0] + "\n");
        session.WriteServedRepos(Plan(project).GitDirs);
        session.WriteServedHooks(gitDirs);
        // What a container in dind could write through a non-recursive bind of the project.
        var planted = Path.Combine(gitDirs[0], "hooks", "post-checkout");
        File.WriteAllText(planted, "#!/bin/sh\ntouch PWNED\n");
        var clonePlanted = Path.Combine(gitDirs[1], "hooks", "post-merge");
        File.WriteAllText(clonePlanted, "#!/bin/sh\ntouch PWNED\n");
        File.AppendAllText(changed, "touch PWNED\n");
        // Git never runs a sample.
        File.WriteAllText(Path.Combine(gitDirs[1], "hooks", "post-merge.sample"), "#!/bin/sh\n");

        File.WriteAllText(session.DockerMarker, "");
        var check = GitCheck.RunAtSessionEnd(project, session);

        Assert.Null(check.Failure);
        Assert.Equal(new[] { planted, changed, clonePlanted }.Order(StringComparer.Ordinal),
            check.Moved.Select(moved => moved.From).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(own));
        Assert.True(File.Exists(Path.Combine(gitDirs[1], "hooks", "post-merge.sample")));
        Assert.True(File.Exists(planted + GitQuarantine.Suffix));
    }

    [Fact]
    public void InADockerSession_AServedClonesConfigFilesAreSavedForTheEndCheck()
    {
        using var t = new TempDir();
        var workspace = t.Sub("workspace");
        var lib = Git.Repo(Path.Combine(workspace, "vendor", "lib"));
        var gitDir = Path.Combine(lib, ".git");
        File.WriteAllText(Path.Combine(gitDir, "config.worktree"), "");
        var clones = Plan(workspace).GitDirs.Select(clone => clone.Path).ToList();

        var plain = new MountPlanner(workspace, t.Sub("home"), clones).EnsureTargetsAndPlan();
        var docker = new MountPlanner(workspace, t.Sub("home"), clones, checkedAtEnd: true).EnsureTargetsAndPlan();

        Assert.DoesNotContain(plain, mount => PathChecks.IsInside(gitDir, mount.Path));
        Assert.Equal(
            [new(Path.Combine(gitDir, "config"), ReadOnly: true, Verify: true),
                new Mount(Path.Combine(gitDir, "config.worktree"), ReadOnly: true, Verify: true)],
            docker.Where(mount => PathChecks.IsInside(gitDir, mount.Path)));
    }

    [Fact]
    public void TheSessionEndCheckMovesAServedClonesPath_WhoseDotGitHasItsInodeButNotItsBirthTime()
    {
        using var t = new TempDir();
        var workspace = t.Sub("workspace");
        var a = Git.Repo(Path.Combine(workspace, "a"));
        var session = new SessionDir("key", t.Sub("runtime", "sessions", "s1"));
        var pinned = Assert.Single(Plan(workspace).GitDirs);
        // As if the host removed a's .git and a new one, given its inode, were made in its place.
        session.WriteServedRepos([pinned with { BirthTime = pinned.BirthTime - 1 }]);

        var check = GitCheck.RunAtSessionEnd(workspace, session);

        Assert.Null(check.Failure);
        Assert.False(Directory.Exists(Path.Combine(a, ".git")));
        Assert.Single(check.Moved);
    }

    [Fact]
    public void ACheckWithNoSessionKeepsClonesTheFilterWouldServe_LeavesOtherClonesFailing_AndMovesTheRest()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Repo(Path.Combine(repo, "plain"));
        var withSubmodule = Git.Repo(Path.Combine(repo, "withsub"));
        Git.Run(withSubmodule, "update-index", "--add", "--cacheinfo", $"160000,{Commit},sub");
        // The sandbox can write .gitmodules, so it can name a clone as a submodule's checkout.
        Git.Repo(Path.Combine(repo, "named"));
        File.WriteAllText(Path.Combine(repo, ".gitmodules"), "[submodule \"x\"]\n\tpath = named\n");
        Git.Run(repo, "init", "-q", "--bare", "bare");
        var choose = NestedExports.ChooseIn(repo, Path.Combine(repo, ".git"));

        NestedRepo At(string relative, NestedKind kind = NestedKind.GitDir) =>
            new(Path.Combine(repo, relative), kind);

        Assert.Equal(NestedChoice.Keep, choose(At("plain/.git")));
        Assert.Equal(NestedChoice.Leave, choose(At("withsub/.git")));
        Assert.Equal(NestedChoice.Leave, choose(At("named/.git")));
        Assert.Equal(NestedChoice.Move, choose(At("bare/HEAD", NestedKind.Bare)));
        Assert.Equal(NestedChoice.Move, choose(At("linked/.git", NestedKind.GitFile)));

        var check = GitCheck.RunWithoutSession(repo, startedWithGit: true, commonGitDir: null, modulesAtStart: null,
            choose);
        Assert.True(Directory.Exists(Path.Combine(repo, "plain", ".git")));
        Assert.True(Directory.Exists(Path.Combine(repo, "withsub", ".git")));
        Assert.True(Directory.Exists(Path.Combine(repo, "named", ".git")));
        Assert.False(File.Exists(Path.Combine(repo, "bare", "HEAD")));
        Assert.Contains("pen left the nested repos", check.Failure);
        Assert.Contains("named", check.Failure);
        Assert.Contains("withsub", check.Failure);
        Assert.DoesNotContain(check.Moved, moved => moved.From.Contains("withsub") || moved.From.Contains("named"));
    }

    [Fact]
    public void ACheckWithNoSessionLeavesEveryClone_WhereTheProjectsIndexCantBeRead_OrTheCloneFailsItsChecks()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        var plain = Git.Repo(Path.Combine(repo, "plain"));
        var checkedOut = Git.Repo(Path.Combine(repo, "checked"));
        // A clone the filter wouldn't serve, as its .git fails the checks the project's own gets.
        File.WriteAllText(Path.Combine(checkedOut, ".git", "commondir"), "../../.git\n");
        NestedRepo At(string relative) => new(Path.Combine(repo, relative), NestedKind.GitDir);

        var readable = NestedExports.ChooseIn(repo, Path.Combine(repo, ".git"));
        Assert.Equal(NestedChoice.Keep, readable(At("plain/.git")));
        Assert.Equal(NestedChoice.Leave, readable(At("checked/.git")));

        // Without the gitlinks, no clone is known to be served, and none is the sandbox's to have made.
        File.WriteAllBytes(Path.Combine(repo, ".git", "index"), "not an index"u8.ToArray());
        var unreadable = NestedExports.ChooseIn(repo, Path.Combine(repo, ".git"));
        Assert.Equal(NestedChoice.Leave, unreadable(At("plain/.git")));
        Assert.Equal(NestedChoice.Move, unreadable(At("linked/.git") with { Kind = NestedKind.GitFile }));

        var check = GitCheck.RunWithoutSession(repo, startedWithGit: true, commonGitDir: null, modulesAtStart: null,
            unreadable);
        Assert.True(Directory.Exists(Path.Combine(plain, ".git")));
        Assert.True(Directory.Exists(Path.Combine(checkedOut, ".git")));
        Assert.Contains("pen left the nested repos", check.Failure);
        Assert.Contains("plain", check.Failure);
        Assert.Contains("checked", check.Failure);
        Assert.Empty(check.Moved);
    }

    /// <summary>Plans a docker session's mounts in the project, with the clones the start leaves to the filter
    /// served.</summary>
    private static IReadOnlyList<Mount> PlanMounts(TempDir t, string dir) =>
        new MountPlanner(dir, t.Sub("home"), [.. Plan(dir).GitDirs.Select(gitDir => gitDir.Path)],
                checkedAtEnd: true)
            .EnsureTargetsAndPlan();

    [Fact]
    public void WhatAClonesConfigIncludesFromItsWorkingTree_IsMountedReadOnly_AsForTheProjectsOwn()
    {
        using var t = new TempDir();
        var workspace = t.Sub("workspace");
        var lib = Git.Repo(Path.Combine(workspace, "vendor", "lib"));
        File.WriteAllText(Path.Combine(lib, ".gitconfig-shared"), "[include]\n\tpath = more.cfg\n");
        File.WriteAllText(Path.Combine(lib, "more.cfg"), "");
        File.WriteAllText(Path.Combine(lib, "wt.cfg"), "");
        File.WriteAllText(Path.Combine(lib, "entry.cfg"), "");
        File.AppendAllText(Path.Combine(lib, ".git", "config"),
            "[includeIf \"gitdir:/nowhere/\"]\n\tpath = ../.gitconfig-shared\n[extensions]\n\tworktreeConfig = true\n");
        File.WriteAllText(Path.Combine(lib, ".git", "config.worktree"), "[include]\n\tpath = ../wt.cfg\n");
        var entry = Directory.CreateDirectory(Path.Combine(lib, ".git", "worktrees", "elsewhere")).FullName;
        File.WriteAllText(Path.Combine(entry, "config.worktree"), "[include]\n\tpath = ../../../entry.cfg\n");

        var mounts = PlanMounts(t, workspace);

        foreach (var name in new[] { ".gitconfig-shared", "more.cfg", "wt.cfg", "entry.cfg" })
            Assert.Contains(new Mount(Path.Combine(lib, name), ReadOnly: true, Verify: true), mounts);
        // The git filter serves the clone's .git: nothing is mounted in it, or made there, but the config files a
        // docker session saves for its end check.
        Assert.DoesNotContain(mounts,
            mount => PathChecks.IsInside(Path.Combine(lib, ".git"), mount.Path) && !mount.Verify);
        Assert.False(File.Exists(Path.Combine(lib, ".git", "hooks", "nothing")));
    }

    [Theory]
    [InlineData("missing.cfg", "doesn't exist")]
    [InlineData("subdir", "which is a directory")]
    [InlineData("own.cfg", "can't keep it read-only there")]
    [InlineData("../../other/.git/inc.cfg", "can't keep it read-only there")]
    public void AClonesIncludePenCantProtect_IsRefused(string include, string expected)
    {
        using var t = new TempDir();
        var workspace = t.Sub("workspace");
        var lib = Git.Repo(Path.Combine(workspace, "vendor", "lib"));
        Git.Repo(Path.Combine(workspace, "other"));
        File.WriteAllText(Path.Combine(workspace, "other", ".git", "inc.cfg"), "");
        Directory.CreateDirectory(Path.Combine(lib, "subdir"));
        File.WriteAllText(Path.Combine(lib, ".git", "own.cfg"), "");
        // Relative to the including file's directory, the clone's .git.
        var path = include switch
        {
            "own.cfg" => include,
            _ => "../" + include,
        };
        File.AppendAllText(Path.Combine(lib, ".git", "config"), $"[include]\n\tpath = {path}\n");

        var message = Assert.Throws<PenException>(() => PlanMounts(t, workspace)).Text();

        Assert.Contains(expected, message);
        Assert.False(File.Exists(Path.Combine(lib, "missing.cfg")));
    }

    [Fact]
    public void AProjectsOwnIncludeInAServedClonesGitDir_IsRefused_WithoutMakingIt()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        var lib = Git.Repo(Path.Combine(repo, "vendor", "lib"));
        File.AppendAllText(Path.Combine(repo, ".git", "config"), "[include]\n\tpath = ../vendor/lib/.git/made.cfg\n");

        var message = Assert.Throws<PenException>(() => PlanMounts(t, repo)).Text();

        Assert.Contains("in the nested repo's vendor/lib/.git, and pen can't keep it read-only there", message);
        Assert.False(File.Exists(Path.Combine(lib, ".git", "made.cfg")));
    }

    [Theory]
    [InlineData("hooks")]
    [InlineData("config.worktree")]
    public void AClonesHooksOrConfigThatsASymlink_IsRefused(string name)
    {
        using var t = new TempDir();
        var workspace = t.Sub("workspace");
        var lib = Git.Repo(Path.Combine(workspace, "lib"));
        var target = Path.Combine(lib, ".git", name);
        if (Directory.Exists(target))
            Directory.Delete(target, recursive: true);
        Directory.CreateDirectory(Path.Combine(lib, "elsewhere"));
        File.CreateSymbolicLink(target, "../elsewhere");

        var message = Assert.Throws<PenException>(() => PlanMounts(t, workspace)).Text();

        Assert.Contains($"lib/.git/{name} is a symlink", message);
    }

    [Fact]
    public void AClonesHooksPathInsideTheProject_Warns_NamingTheClone()
    {
        using var t = new TempDir();
        var workspace = t.Sub("workspace");
        Git.Repo(Path.Combine(workspace, "plain"));
        var husky = Git.Repo(Path.Combine(workspace, "husky"));
        // Up out of the clone, still in the project the sandbox can write.
        var outer = Git.Repo(Path.Combine(workspace, "outer"));
        File.AppendAllText(Path.Combine(husky, ".git", "config"), "[core]\n\thooksPath = .husky\n");
        File.AppendAllText(Path.Combine(outer, ".git", "config"), "[core]\n\thooksPath = ../shared-hooks\n");
        var project = Project.Resolve(workspace, t.Host(t.Sub("home")));
        List<string> warnings = [];

        HooksPath.WarnIfWritableInClones(project, [.. Plan(workspace).GitDirs.Select(gitDir => gitDir.Path)],
            t.Host(t.Sub("home")), warnings.Add, name => name == "GIT_CONFIG_NOSYSTEM" ? "1" : null);

        var warning = Assert.Single(warnings);
        Assert.StartsWith("in the nested repos ", warning);
        Assert.Contains("husky", warning);
        Assert.Contains("outer", warning);
        Assert.DoesNotContain("plain", warning);
        Assert.Contains("core.hooksPath", warning);
    }

    [Fact]
    public void AClonesIncludedFile_WarnsWhereTheFileSystemMayFoldCase()
    {
        using var t = new TempDir();
        var workspace = t.Sub("workspace");
        var lib = Git.Repo(Path.Combine(workspace, "lib"));
        Git.Repo(Path.Combine(workspace, "plain"));
        File.WriteAllText(Path.Combine(lib, "shared.cfg"), "");
        File.AppendAllText(Path.Combine(lib, ".git", "config"), "[include]\n\tpath = ../shared.cfg\n");
        var planner = new MountPlanner(workspace, t.Sub("home"),
            [.. Plan(workspace).GitDirs.Select(gitDir => gitDir.Path)], checkedAtEnd: true);
        planner.EnsureTargetsAndPlan();
        List<string> warnings = [];

        NestedExports.WarnIfIncludesMayFold(workspace, Path.Combine(workspace, ".pen"), planner.CloneIncludes,
            warnings.Add, _ => false);
        Assert.Empty(warnings);
        NestedExports.WarnIfIncludesMayFold(workspace, Path.Combine(workspace, ".pen"), planner.CloneIncludes,
            warnings.Add, _ => true);

        var warning = Assert.Single(warnings);
        Assert.Contains("lib/shared.cfg", warning);
        Assert.Contains("another case of its name", warning);
    }

    [Fact]
    public void AClonesIncludeOfAFileOutsideEveryClone_WarnsToo_ButNotTheProjectsOwnIncludes()
    {
        using var t = new TempDir();
        var workspace = Git.Repo(t.Sub("workspace"));
        var lib = Git.Repo(Path.Combine(workspace, "lib"));
        File.WriteAllText(Path.Combine(workspace, "shared.cfg"), "");
        File.WriteAllText(Path.Combine(workspace, "own.cfg"), "");
        File.AppendAllText(Path.Combine(lib, ".git", "config"), "[include]\n\tpath = ../../shared.cfg\n");
        File.AppendAllText(Path.Combine(workspace, ".git", "config"), "[include]\n\tpath = ../own.cfg\n");
        var planner = new MountPlanner(workspace, t.Sub("home"),
            [.. Plan(workspace).GitDirs.Select(gitDir => gitDir.Path)], checkedAtEnd: true);
        var mounts = planner.EnsureTargetsAndPlan();
        List<string> warnings = [];

        NestedExports.WarnIfIncludesMayFold(workspace, Path.Combine(workspace, ".pen"), planner.CloneIncludes,
            warnings.Add, _ => true);

        Assert.Contains(mounts, mount => mount.Path == Path.Combine(workspace, "shared.cfg") && mount.Verify);
        Assert.Equal([Path.Combine(workspace, "shared.cfg")], planner.CloneIncludes);
        var warning = Assert.Single(warnings);
        Assert.StartsWith("shared.cfg, ", warning);
        Assert.DoesNotContain("own.cfg", warning);
    }
}
