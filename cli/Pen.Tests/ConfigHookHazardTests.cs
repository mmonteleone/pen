namespace Pen.Tests;

/// <summary>
/// Hooks named in config (hook.&lt;name&gt;.command, which Git 2.54 and later run whatever core.hooksPath says) are
/// handled as every other setting that runs a program, core.fsmonitor among them: by the config file they're in.
/// Each replay first shows that plain Git really runs the planted hook, then that the check leaves nothing for Git to
/// run it from: a config.worktree, the repo's config, a module repo and its config, a late config.worktree a start
/// adopts, and a repo in the git dir (the check pen worktree add runs).
/// </summary>
public sealed class ConfigHookHazardTests : IDisposable
{
    private const string Key = "pen-test-12345678";
    private const UnixFileMode Dir755 = (UnixFileMode)0b111_101_101;

    private readonly TempDir _t = new();
    private readonly string _repo;
    private readonly string _git;
    private readonly string _hook;
    private readonly string _marker;

    public ConfigHookHazardTests()
    {
        _repo = Git.Repo(_t.Sub("repo"));
        _git = Path.Combine(_repo, ".git");
        _marker = Path.Combine(_t.Path, "ran");
        _hook = Path.Combine(_t.Path, "hook.sh");
        File.WriteAllText(_hook, $"#!/bin/sh\ntouch '{_marker}'\n");
        File.SetUnixFileMode(_hook, Dir755);
    }

    public void Dispose() => _t.Dispose();

    /// <summary>Config naming a hook that runs on every ref update, whatever core.hooksPath is.</summary>
    private string ConfigHook =>
        $"[hook \"planted\"]\n\tcommand = {_hook}\n\tevent = reference-transaction\n\tevent = post-index-change\n";

    /// <summary>Records a session's start in <paramref name="dir"/>, as SessionRunner does, without opening it.</summary>
    private SessionDir Started(string dir, string id = "aaaaaaaa", IReadOnlyList<SessionDir>? running = null)
    {
        var open = running ?? [];
        var lists = ModuleBaseline.ReadOpenLists(open, _git, dir);
        var mounts = new MountPlanner(dir, "/nonexistent-home", checkedAtEnd: true).EnsureTargetsAndPlan();
        var found = RepoScan.FindModuleRepos(_git);
        var modules = ModuleBaseline.Choose(found, lists);
        var session = new SessionDir(Key, _t.Sub("runtime", "sessions", id));
        File.WriteAllText(session.StartedWithGit, _git + "\n");
        session.WriteModules(modules);
        ProtectedFiles.Save(session, mounts, dir, open, found.Except(modules, StringComparer.Ordinal).ToList());
        return session;
    }

    /// <summary>Updates a ref in <paramref name="dir"/> with plain Git, as the user would.</summary>
    private static void UpdateARef(string dir) =>
        Git.Run(dir, "update-ref", "refs/pen-canary/" + Guid.NewGuid().ToString("N"), "HEAD");

    private void AssertFires(string dir)
    {
        File.Delete(_marker);
        UpdateARef(dir);
        Assert.True(File.Exists(_marker), "the replay isn't real: the planted hook didn't run before the check");
        File.Delete(_marker);
    }

    private void AssertDoesntFire(string dir)
    {
        File.Delete(_marker);
        try
        {
            UpdateARef(dir);
        }
        catch (InvalidOperationException)
        {
            // no repo there any more
        }
        Assert.False(File.Exists(_marker), "the planted hook ran");
    }

    /// <summary>What an agent can make: a worktree git and the check both take for one, with config in its entry.</summary>
    private (string Checkout, string File) ForgeWorktree(string name)
    {
        var checkout = Path.Combine(_repo, name);
        Git.Run(_repo, "-c", "core.hooksPath=/dev/null", "worktree", "add", "-q", "--detach", checkout);
        var file = Path.Combine(_git, "worktrees", name, "config.worktree");
        File.WriteAllText(file, ConfigHook);
        return (checkout, file);
    }

    /// <summary>A module repo in .git/modules with its checkout in the project, as git and the check take one.</summary>
    private (string Module, string Checkout) PlantModule(string name)
    {
        var module = Path.Combine(_git, "modules", name);
        var checkout = Path.Combine(_repo, name);
        Directory.CreateDirectory(Path.Combine(_git, "modules"));
        Git.Run(_repo, "init", "-q", "--separate-git-dir=" + module, checkout);
        Git.Run(checkout, "commit", "-q", "--allow-empty", "-m", "init");
        File.AppendAllText(Path.Combine(module, "config"), $"[core]\n\tworktree = {checkout}\n");
        return (module, checkout);
    }

    [Fact]
    public void SessionEnd_QuarantinesANewConfigWorktree_ThatNamesAHook()
    {
        GitFeatures.SkipUnlessGit(2, 54, "run hooks named in config");
        Git.Run(_repo, "config", "extensions.worktreeConfig", "true");
        var session = Started(_repo);
        var (checkout, file) = ForgeWorktree("forged");
        AssertFires(checkout);

        var check = GitCheck.RunAtSessionEnd(_repo, session);

        Assert.Null(check.Failure);
        var moved = Assert.IsType<Quarantined.Moved>(Assert.Single(check.Moved));
        Assert.Equal(file, moved.From);
        Assert.Equal(ConfigHook, File.ReadAllText(moved.To));
        AssertDoesntFire(checkout);
    }

    [Fact]
    public void SessionEnd_PutsBackTheReposConfig_ThatAHookWasAddedTo()
    {
        GitFeatures.SkipUnlessGit(2, 54, "run hooks named in config");
        var config = Path.Combine(_git, "config");
        var original = File.ReadAllText(config);
        var session = Started(_repo);
        File.AppendAllText(config, ConfigHook); // through .git/CONFIG, on a case-insensitive filesystem
        AssertFires(_repo);

        var check = GitCheck.RunAtSessionEnd(_repo, session);

        Assert.Null(check.Failure);
        Assert.Equal(original, File.ReadAllText(config));
        AssertDoesntFire(_repo);
    }

    [Fact]
    public void SessionEnd_QuarantinesAModuleRepoMadeDuringTheSession_WhoseConfigNamesAHook()
    {
        GitFeatures.SkipUnlessGit(2, 54, "run hooks named in config");
        var session = Started(_repo);
        var (module, checkout) = PlantModule("sub");
        File.AppendAllText(Path.Combine(module, "config"), ConfigHook);
        AssertFires(checkout);

        var check = GitCheck.RunAtSessionEnd(_repo, session);

        Assert.Null(check.Failure);
        Assert.Contains(check.Moved, q => q.From == module && q is Quarantined.Moved);
        AssertDoesntFire(checkout);
    }

    [Fact]
    public void SessionEnd_PutsBackAModuleReposConfig_ThatAHookWasAddedTo()
    {
        GitFeatures.SkipUnlessGit(2, 54, "run hooks named in config");
        var (module, checkout) = PlantModule("sub");
        var config = Path.Combine(module, "config");
        var original = File.ReadAllText(config);
        var session = Started(_repo);
        File.AppendAllText(config, ConfigHook);
        AssertFires(checkout);

        var check = GitCheck.RunAtSessionEnd(_repo, session);

        Assert.Null(check.Failure);
        Assert.DoesNotContain(check.Moved, q => q.From == module);
        Assert.Equal(original, File.ReadAllText(config));
        AssertDoesntFire(checkout);
    }

    [Fact]
    public void AStartAdoptsALateConfigWorktree_ThatNamesAHook_AndItsEndQuarantinesIt_Unchanged()
    {
        GitFeatures.SkipUnlessGit(2, 54, "run hooks named in config");
        Git.Run(_repo, "config", "extensions.worktreeConfig", "true");
        var first = Started(_repo);
        var (checkout, file) = ForgeWorktree("forged");
        var second = Started(_repo, "bbbbbbbb", [first]);
        Assert.True(Assert.Single(ProtectedFiles.Read(second)!.Files, f => f.Path == file).Adopted);
        AssertFires(checkout);

        var check = GitCheck.RunAtSessionEnd(_repo, second);

        Assert.Null(check.Failure);
        Assert.Contains(check.Moved, q => q.From == file);
        AssertDoesntFire(checkout);
    }

    [Fact]
    public void TheCheckPenWorktreeAddRuns_TakesARepoInTheGitDirApart_WhoseConfigNamesAHook()
    {
        GitFeatures.SkipUnlessGit(2, 54, "run hooks named in config");
        var planted = Path.Combine(_git, "foo", "bar");
        Git.Run(_git, "init", "-q", "--bare", planted);
        File.AppendAllText(Path.Combine(planted, "config"), ConfigHook);
        var tree = Git.Run(planted, "hash-object", "-w", "-t", "tree", "/dev/null").Trim();
        Git.Run(planted, "update-ref", "refs/pen-canary/before", tree);
        Assert.True(File.Exists(_marker), "the replay isn't real: the planted hook didn't run before the check");
        File.Delete(_marker);

        var check = GitCheck.RunOnCommonGitDir(_repo, _git);

        Assert.Null(check.Failure);
        Assert.Contains(check.Moved, q => q.From == Path.Combine(planted, "HEAD") && q is Quarantined.Moved);
        // Without its HEAD, Git there finds the repo's own git dir instead, which names no hook.
        Git.Run(planted, "update-ref", "refs/pen-canary/after", tree);
        Assert.False(File.Exists(_marker), "the planted hook ran");
    }
}
