using System.Diagnostics.CodeAnalysis;
using Pen.Platform;
using Pen.Sessions;
using Pen.Shared.Git;

namespace Pen.GitProtection;

/// <summary>
/// Plans the mounts over the project mount that keep the agent from changing what host git reads or runs.
/// </summary>
/// <remarks>
/// <para>
/// The project dir is checked by <see cref="RepoGuard.CheckAtStart"/> first, and messages are relative to it. The
/// host user's home is for includes of ~/ paths.
/// </para>
/// <para>
/// It creates what must exist to be mounted (.pen/, .git/hooks, and a few files inside .git) so that the agent can't
/// create them instead. Like the rest of <see cref="RepoGuard"/>, it reads files directly and never runs git.
/// </para>
/// <para>
/// For a linked worktree, the main repo's git dir (the common dir: objects, refs, the worktree's own entry) is
/// mounted read-write, protected like a main checkout's .git; the worktree's .git file read-only; and the main
/// checkout's own HEAD and index read-only, since the main checkout isn't visible in the sandbox. The submodule repos
/// kept in that git dir are protected the same way (<see cref="ProtectModuleRepos"/>).
/// </para>
/// <para>
/// The git filter serves each plain clone inside the project (<paramref name="clones"/>, their .git dirs), so nothing
/// is mounted in one; what their config includes from outside them gets the same read-only mounts as the project's
/// own (<see cref="ProtectClone"/>). It serves the common dir of each linked worktree inside the project of a repo
/// outside it (<paramref name="worktrees"/>) too: each worktree's .git file is mounted read-only, and what the common
/// dir's config includes gets the same protection as a clone's.
/// </para>
/// <para>
/// The git filter serves every git dir the agent can reach, and its mount hides any made inside one. Config may include
/// a file in the project's own git dir only directly in it, and not one of Git's state files there, which the filter
/// lets the agent write (COMMIT_EDITMSG, say): the filter keeps the rest read-only. It may include no file in a nested
/// clone's or a linked worktree's common dir. A file the config includes from the project's working tree is mounted
/// read-only alone, which holds only until that file or a directory above it is replaced or renamed, so only a docker
/// session (<paramref name="checkedAtEnd"/>), whose end check puts each such file back, may have one; any other refuses
/// it, since host Git may run while it does.
/// </para>
/// <para>
/// In a docker session the clones' own config files are saved too, as a main checkout's are: a container the agent
/// starts in dind can bind the project without the filter's mounts (a non-recursive bind) and reach them, so the
/// session-end check puts them back.
/// </para>
/// </remarks>
internal sealed class MountPlanner(
    string dir,
    string hostHome,
    IReadOnlyList<string>? clones = null,
    IReadOnlyList<ServedWorktree>? worktrees = null,
    bool checkedAtEnd = false)
{
    /// <summary>The .git dirs of the clones the git filter serves, where no mount can be made.</summary>
    private readonly IReadOnlyList<string> _clones = clones ?? [];

    /// <summary>The linked worktrees inside the project whose common dirs outside it the git filter serves.</summary>
    private readonly IReadOnlyList<ServedWorktree> _worktrees = worktrees ?? [];

    /// <summary>The git dirs the filter serves where no mount can be made: the clones' and the common dirs.</summary>
    private IEnumerable<string> Served => _clones.Concat(_worktrees.Select(worktree => worktree.CommonDir));

    /// <summary>The project's own git dir, which the filter serves too: its .git, or the common dir of the linked
    /// worktree it is; null outside a repo, until <see cref="EnsureTargetsAndPlan"/> finds it.</summary>
    private string? _ownGitDir;

    /// <summary>The mounts so far, in the order they're planned; a path can be in it more than once.</summary>
    private readonly List<Mount> _mounts = [];

    /// <summary>The files the clones' config includes, as planned, each once.</summary>
    private readonly List<string> _cloneIncludes = [];

    /// <summary>
    /// The config files this run reads, each once however many walks reach it. It lives only as long as the planner,
    /// which plans once, since the files can change before the next session.
    /// </summary>
    private readonly GitConfigIncludes _includes = new(hostHome);

    /// <summary>
    /// Creates what must exist to be mounted, if it's missing, and plans the project's mounts. Call it once per
    /// planner.
    /// </summary>
    /// <returns>
    /// The mounts in the order first planned, one per path. A path planned more than once keeps its first mount,
    /// verified if any of its mounts was.
    /// </returns>
    public IReadOnlyList<Mount> EnsureTargetsAndPlan()
    {
        var git = Path.Combine(dir, ".git");
        if (Directory.Exists(git))
            PlanMainCheckout(git);
        else if (File.Exists(git))
            PlanLinkedWorktree(git);
        foreach (var clone in _clones)
        {
            ProtectClone(clone);
            if (checkedAtEnd)
                VerifyClone(clone);
        }
        foreach (var worktree in _worktrees)
        {
            // The .git file names the git dir, so the agent must not repoint it. Not verified: host Git removes it
            // with its worktree, and the watcher moves it aside if it changes.
            RequireNotLink(dir, worktree.GitFile);
            _mounts.Add(new(worktree.GitFile, ReadOnly: true));
        }
        foreach (var common in _worktrees.Select(worktree => worktree.CommonDir).Distinct(StringComparer.Ordinal))
            ProtectClone(common);

        // .pen/ sets the next session's policy, so the agent must not change or create it.
        var penDir = Path.Combine(dir, ".pen");
        EnsureDirectory(dir, penDir);
        _mounts.Add(new(penDir, ReadOnly: true));

        // A file that's also read as config is verified however else it's mounted.
        return [.. _mounts.GroupBy(m => m.Path, StringComparer.Ordinal)
            .Select(g => g.First() with { Verify = g.Any(m => m.Verify) })];
    }

    /// <summary>
    /// Gets the files the served clones' config includes, each mounted read-only alone, in the order first planned,
    /// once <see cref="EnsureTargetsAndPlan"/> has run.
    /// </summary>
    public IReadOnlyList<string> CloneIncludes => _cloneIncludes;

    /// <summary>Plans the mounts for a main checkout, whose .git is <paramref name="git"/>.</summary>
    private void PlanMainCheckout(string git)
    {
        _ownGitDir = git;
        ProtectGitDir(git, git);
        ProtectModuleRepos(git);
    }

    /// <summary>Plans the mounts for a linked worktree, whose .git file is <paramref name="git"/>.</summary>
    private void PlanLinkedWorktree(string git)
    {
        var common = RepoScan.ResolveLinkedWorktree(git, dir)?.CommonDir
            ?? throw new PenException(".git is a file that isn't a valid linked worktree");
        _ownGitDir = common;
        ProtectGitDir(common, common);
        foreach (var name in new[] { "HEAD", "index" })
        {
            var file = Path.Combine(common, name);
            if (!File.Exists(file))
                continue;
            RequireNotLink(dir, file);
            // Not verified: the main checkout's git changes these legitimately.
            _mounts.Add(new(file, ReadOnly: true));
        }
        // The .git file names the git dir, so the agent must not repoint it.
        _mounts.Add(new(git, ReadOnly: true, Verify: true));
        ProtectModuleRepos(common);
    }

    /// <summary>
    /// Plans the mounts over a git dir (the project's .git, the common dir of the worktree it is, or a module repo in
    /// either) that keep the agent from changing what host git reads as config or runs as hooks, for this checkout
    /// and every other worktree sharing the dir. All of <paramref name="common"/>, the project's git dir, is writable
    /// in the sandbox, whichever repo in it <paramref name="gitDir"/> is.
    /// </summary>
    private void ProtectGitDir(string gitDir, string common)
    {
        // The git dir itself becomes a mount point, so it can't be renamed away and replaced.
        _mounts.Add(new(gitDir, ReadOnly: false));

        var config = Path.Combine(gitDir, "config");
        EnsureFile(config);
        _mounts.Add(new(config, ReadOnly: true, Verify: true));

        var hooks = Path.Combine(gitDir, "hooks");
        EnsureDirectory(dir, hooks);
        _mounts.Add(new(hooks, ReadOnly: true));

        var worktreeConfig = AddIncludes(common, config);
        // With extensions.worktreeConfig, git also reads config.worktree files, which the agent could otherwise
        // create. Any true value is enough, since includeIf conditions may differ in another worktree or branch
        // sharing this git dir.
        AddWorktreeConfig(common, Path.Combine(gitDir, "config.worktree"), worktreeConfig);
        ProtectWorktreeEntries(gitDir, common, worktreeConfig);
    }

    /// <summary>
    /// Plans the mounts over each linked worktree's entry in <paramref name="gitDir"/>.
    /// <paramref name="worktreeConfig"/> is whether any config in the git dir may enable extensions.worktreeConfig.
    /// </summary>
    /// <remarks>
    /// Host git in each linked worktree reads config and hooks from wherever its commondir points. The worktrees the
    /// project dir doesn't contain aren't visible in the sandbox, so their entries are read-only as a whole.
    /// </remarks>
    private void ProtectWorktreeEntries(string gitDir, string common, bool worktreeConfig)
    {
        var worktrees = Path.Combine(gitDir, "worktrees");
        if (PathChecks.IsLink(worktrees))
            throw new PenException($"{FormatPath(worktrees)} is a symlink, which pen doesn't support");
        if (!Directory.Exists(worktrees))
            return;
        // This is a mount point too, so the entries mounted below can't be moved aside together and replaced with
        // forged ones.
        _mounts.Add(new(worktrees, ReadOnly: false));
        foreach (var entry in Directory.EnumerateDirectories(worktrees).Order(StringComparer.Ordinal))
            ProtectWorktreeEntry(entry, common, worktreeConfig);
    }

    /// <summary>
    /// Plans the mounts over one linked worktree's entry, &lt;git dir&gt;/worktrees/&lt;name&gt;.
    /// <paramref name="worktreeConfig"/> is whether any config in the git dir may enable extensions.worktreeConfig.
    /// </summary>
    private void ProtectWorktreeEntry(string entry, string common, bool worktreeConfig)
    {
        if (PathChecks.IsLink(entry))
            throw new PenException($"{FormatPath(entry)} is a symlink, which pen doesn't support");
        var commondir = Path.Combine(entry, "commondir");
        if (PathChecks.ExistsOrIsLink(commondir))
            RequireNotLink(dir, commondir);
        if (!RepoScan.IsWorktreeInside(dir, entry))
        {
            // The worktree isn't visible in the sandbox, so its entry looks dangling there and `git worktree prune`
            // would delete it. Read-only keeps it, and its HEAD, index and commondir.
            _mounts.Add(new(entry, ReadOnly: true));
            // Its config can include a file in the writable project.
            var worktreeFile = Path.Combine(entry, "config.worktree");
            RequireNotLink(dir, worktreeFile);
            AddIncludes(common, worktreeFile);
            return;
        }
        if (PathChecks.ExistsOrIsLink(commondir))
            _mounts.Add(new(commondir, ReadOnly: true, Verify: true));
        AddWorktreeConfig(common, Path.Combine(entry, "config.worktree"), worktreeConfig);
    }

    /// <summary>
    /// Plans the mounts that keep the agent from changing what host git reads as config for a clone inside the
    /// project, whose .git is <paramref name="gitDir"/>: the files its config, its config.worktree and its worktree
    /// entries' config.worktree include from the working tree, as for the project's own git dir.
    /// </summary>
    /// <remarks>
    /// The git filter serves the clone's .git: the agent can't write its config, hooks or worktree entries, or create a
    /// config.worktree there, and nothing can be mounted in it. Its config, config.worktree and hooks dir mustn't be
    /// symlinks, which would lead host git to files the filter doesn't serve.
    /// </remarks>
    private void ProtectClone(string gitDir)
    {
        var start = _mounts.Count;
        var config = Path.Combine(gitDir, "config");
        RequireNotLink(dir, config);
        RequireNotLink(dir, Path.Combine(gitDir, "hooks"));
        AddIncludes(gitDir, config);
        var worktreeFile = Path.Combine(gitDir, "config.worktree");
        RequireNotLink(dir, worktreeFile);
        AddIncludes(gitDir, worktreeFile);
        var worktrees = Path.Combine(gitDir, "worktrees");
        if (PathChecks.IsLink(worktrees))
            throw new PenException($"{FormatPath(worktrees)} is a symlink, which pen doesn't support");
        IEnumerable<string> entries = Directory.Exists(worktrees)
            ? Directory.EnumerateDirectories(worktrees).Order(StringComparer.Ordinal)
            : [];
        foreach (var entry in entries)
        {
            if (PathChecks.IsLink(entry))
                throw new PenException($"{FormatPath(entry)} is a symlink, which pen doesn't support");
            var entryFile = Path.Combine(entry, "config.worktree");
            RequireNotLink(dir, entryFile);
            AddIncludes(gitDir, entryFile);
        }
        // Every mount the walks above planned is an included file's.
        foreach (var mount in _mounts.Skip(start))
        {
            if (!_cloneIncludes.Contains(mount.Path, StringComparer.Ordinal))
                _cloneIncludes.Add(mount.Path);
        }
    }

    /// <summary>
    /// Saves, for the session-end check, the files in a served clone's .git that host Git reads as config or follows
    /// to another git dir: its config and config.worktree, and each worktree entry's commondir and config.worktree,
    /// where there's one. Nothing is mounted for them: the git filter serves the .git.
    /// </summary>
    private void VerifyClone(string gitDir)
    {
        List<string> files = [Path.Combine(gitDir, "config"), Path.Combine(gitDir, "config.worktree")];
        var worktrees = Path.Combine(gitDir, "worktrees");
        if (Directory.Exists(worktrees))
        {
            foreach (var entry in Directory.EnumerateDirectories(worktrees).Order(StringComparer.Ordinal))
                files.AddRange([Path.Combine(entry, "commondir"), Path.Combine(entry, "config.worktree")]);
        }
        foreach (var file in files.Where(File.Exists))
        {
            RequireNotLink(dir, file);
            _mounts.Add(new(file, ReadOnly: true, Verify: true));
        }
    }

    /// <summary>
    /// Plans the mounts over each submodule repo kept in <paramref name="common"/> (see
    /// <see cref="RepoScan.FindModuleRepos"/>): the same protection as the git dir itself.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Host git running in a submodule checkout reads its config and runs its hooks. A module repo that's a symlink
    /// or has a commondir is refused, since either makes git read config and hooks from another directory.
    /// </para>
    /// <para>
    /// Each directory between <paramref name="common"/> and a module repo (modules/, the levels of a name with "/" in
    /// it, a worktree's entry) is a mount point too, like the repo itself: otherwise one could be moved aside, taking
    /// the repo's mounts with it, and a forged repo made at the path the session-end check knows as a submodule's.
    /// </para>
    /// </remarks>
    private void ProtectModuleRepos(string common)
    {
        foreach (var repo in RepoScan.FindModuleRepos(common))
            ProtectModuleRepo(repo, common);
    }

    /// <summary>Plans the mounts over one submodule repo kept in <paramref name="common"/>.</summary>
    private void ProtectModuleRepo(string repo, string common)
    {
        if (PathChecks.IsLink(repo))
        {
            throw new PenException($"{FormatPath(repo)} is a symlink, which pen doesn't support: " +
                $"a submodule's git dir has to be a real directory inside {FormatPath(common)}");
        }

        var commondir = Path.Combine(repo, "commondir");
        if (PathChecks.ExistsOrIsLink(commondir))
        {
            throw new PenException($"{FormatPath(commondir)} exists, which a submodule's repo never has: it " +
                "makes git read config and hooks from another directory",
                hint: "inspect it and remove it, then try again");
        }

        // One under a path already mounted read-only (an external worktree's entry) is left alone: it's read-only
        // with it, and a writable mount of its own would undo that, though what its config includes can still be
        // writable.
        if (_mounts.Any(m => m.ReadOnly && PathChecks.IsInside(m.Path, repo)))
        {
            foreach (var name in new[] { "config", "config.worktree" })
            {
                var file = Path.Combine(repo, name);
                RequireNotLink(dir, file);
                AddIncludes(common, file);
            }
            return;
        }
        foreach (var between in ListDirsBetween(common, repo))
            _mounts.Add(new(between, ReadOnly: false));
        ProtectGitDir(repo, common);
    }

    /// <summary>Lists the directories strictly between <paramref name="common"/> and <paramref name="repo"/>.</summary>
    /// <returns>The directories, outermost first.</returns>
    private static Stack<string> ListDirsBetween(string common, string repo) =>
        new(Paths.EnumerateAncestors(repo)
            .TakeWhile(parent => parent != common && PathChecks.IsInside(common, parent)));

    /// <summary>
    /// Plans a read-only mount over a config.worktree, with its includes. Unless extensions.worktreeConfig may be on
    /// (<paramref name="enabled"/>), only an existing file is mounted.
    /// </summary>
    private void AddWorktreeConfig(string common, string path, bool enabled)
    {
        if (!enabled && !PathChecks.ExistsOrIsLink(path))
            return;
        EnsureFile(path);
        _mounts.Add(new(path, ReadOnly: true, Verify: true));
        AddIncludes(common, path);
    }

    /// <summary>
    /// Plans read-only mounts over the files <paramref name="configFile"/>'s include.path and includeIf.*.path
    /// settings name, recursively, wherever they're inside the project or <paramref name="common"/>, refusing those the
    /// agent could change while host Git may run.
    /// </summary>
    /// <returns>Whether any file in the walk sets extensions.worktreeConfig.</returns>
    /// <remarks>
    /// <para>
    /// The project and the project's git dir are what the sandbox can write, whichever repo in the git dir the
    /// including file belongs to, however a path into them is spelled (<see cref="SpellInSandbox"/>). The agent could
    /// write a file there and host git would read it as config. A file in a git dir the filter serves is refused unless
    /// the filter keeps it read-only (<see cref="RefuseIfServed"/>), and is mounted read-only too, for a docker
    /// session's end check; one in the working tree is mounted read-only in a docker session, by the path spelled from
    /// the project, and refused otherwise (<see cref="ProtectIncludedFile"/>). A missing one inside the git dir is
    /// created empty; a missing one in the working tree is refused, since creating it would add a file to the project.
    /// A directory there is refused: it isn't mounted, so the agent could replace it with a file. A path that wasn't
    /// valid UTF-8 is refused: decoded, it has U+FFFD where git has other bytes, so Pen would protect a different file
    /// from the one git reads.
    /// </para>
    /// <para>
    /// A path with a ".." that leaves a directory the sandbox can replace is refused (<see cref="CanBeReplaced"/>): the
    /// agent could make that directory a symlink, and git would read a file next to where it leads, which nothing
    /// protects. The including file's own directory and its ancestors are pinned (<see cref="CanBeReplaced"/>), so
    /// "../x" from it is fine. A path the OS walks through a symlink in the sandbox is refused too, whether it's
    /// spelled through that symlink or a symlink outside leads to it: the agent could repoint it.
    /// </para>
    /// <para>
    /// The agent can write some of these files, so each is walked only once, and a walk over
    /// <see cref="GitConfigIncludes.MaxFiles"/> files is refused. Depth itself isn't limited, since a file first met
    /// deep down mustn't lose what it includes when it's met again higher up. Files are keyed by path as written, not
    /// real path (<see cref="IncludeLocation.Path"/>): a relative include resolves from there. A ~user or %(prefix)
    /// path is refused: Pen can't tell where it leads.
    /// </para>
    /// </remarks>
    private bool AddIncludes(string common, string configFile)
    {
        // Each walk starts afresh: a file seen in another walk is followed again in this one.
        var visited = new HashSet<string>(StringComparer.Ordinal) { configFile };
        return FollowIncludes(common, configFile, Paths.GetParent(configFile), visited);
    }

    /// <summary>
    /// Follows <paramref name="configFile"/>'s includes, within one walk, whose config files met so far are in
    /// <paramref name="visited"/>. <paramref name="realDir"/> is the directory the file really is in, spelled from the
    /// project or git dir if it's in one (<see cref="SpellInSandbox"/>).
    /// </summary>
    /// <returns>Whether it or any file it leads to sets extensions.worktreeConfig.</returns>
    /// <remarks>
    /// Every include is followed, whatever its <see cref="IncludeReading"/>: conditional includes for every worktree
    /// and branch, and the forms git ignores too, conservatively.
    /// </remarks>
    private bool FollowIncludes(string common, string configFile, string realDir, HashSet<string> visited)
    {
        if (!_includes.TryRead(configFile, out var lines, out var error, out var hint))
            throw new PenException(error, hint: hint);
        var worktreeConfig = false;
        foreach (var (entry, include) in lines)
        {
            if (entry.Section == "extensions" && entry.Key == "worktreeconfig" && GitConfigFile.IsTrue(entry.Value))
                worktreeConfig = true;
            if (include is null)
                continue;
            var location = Locate(configFile, include, path => CanBeReplaced(common, realDir, path));
            var real = SpellInSandbox(common, location.Real);
            var written = SpellInSandbox(common, location.Written);
            if (written is not null && written != (real ?? location.Real))
            {
                throw IsOtherSpelling(written, real ?? location.Real)
                    ? OtherSpelling(configFile, written, real ?? location.Real)
                    : ThroughSymlink(configFile, written);
            }
            // The walk's two checks depend on the including file, whose directories are pinned, so they come before
            // a file already visited is skipped. The ".." check comes first for its own message, since a symlink
            // the sandbox can repoint, followed by "..", fails both.
            if (location.UndoesReplaceable)
            {
                throw new PenException($"{FormatPath(configFile)} includes {Out.Field(include.Value)}, whose \"..\" " +
                    "passes through a directory the agent could replace with a symlink, so that git on this machine " +
                    "would read a file pen doesn't protect",
                    hint: "write the include's path without that \"..\" or remove the include, then try again");
            }

            // Spelled from outside, a path can still lead through an outside symlink into the sandbox and then
            // through a symlink there, which the agent can repoint.
            if (location.FollowsReplaceableLink)
                throw ThroughSymlink(configFile, written ?? location.Written);

            if (!visited.Add(location.Path))
                continue;
            if (visited.Count > GitConfigIncludes.MaxFiles)
            {
                throw new PenException($"{FormatPath(configFile)} takes git config includes past " +
                    $"{GitConfigIncludes.MaxFiles} files, more than pen will follow",
                    hint: "remove it or the includes in it, then try again");
            }

            if (Directory.Exists(location.Real))
            {
                // Git fails on a directory when it reaches the include, so one outside the sandbox is left alone. One
                // the sandbox can write isn't mounted, so the agent could replace it with a file git would read: for a
                // conditional include, once the agent makes the condition hold (by switching branch, say).
                if (real is not null)
                {
                    throw new PenException($"{FormatPath(configFile)} includes {FormatPath(real)}, " +
                        "which is a directory: git can't read it as config, and the agent could replace it with a " +
                        "file that git on this machine would read",
                        hint: "point the include at a file or remove it, then try again");
                }
                continue;
            }
            RefuseIfServed(configFile, real ?? location.Real);
            if (real is not null)
                ProtectIncludedFile(configFile, real);
            // Even host-only includes can enable worktreeConfig or include another file that the sandbox can write.
            worktreeConfig |= FollowIncludes(common, location.Path, Paths.GetParent(real ?? location.Real), visited);
        }
        return worktreeConfig;
    }

    /// <summary>
    /// Finds the file an include in <paramref name="configFile"/> names, noting a ".." on the way that comes after a
    /// name <paramref name="canBeReplaced"/> holds for, and a symlink on the way it holds for.
    /// </summary>
    /// <exception cref="PenException">
    /// The path isn't valid UTF-8, is a form Pen can't resolve, or can't be followed.
    /// </exception>
    private IncludeLocation Locate(string configFile, ConfigInclude include, Func<string, bool> canBeReplaced)
    {
        var opened = include.Target switch
        {
            GitConfigFile.ExpandedPath.Expanded expanded => expanded.Path,
            GitConfigFile.ExpandedPath.Refused { Refusal: GitConfigFile.PathRefusal.NotUtf8 } =>
                throw new PenException($"{FormatPath(configFile)} includes a path that isn't valid UTF-8, so " +
                    "pen can't tell which file git would read",
                    hint: "remove the include or rename the file, then try again"),
            _ => throw new PenException($"{FormatPath(configFile)} includes {Out.Field(include.Value)}, and " +
                "pen can't resolve that form of path, so it can't tell which file git " +
                "would read", hint: "write the path out in full or remove the include, then try again"),
        };

        if (!TryLocate(opened, canBeReplaced, out var location))
        {
            throw new PenException($"{FormatPath(configFile)} includes " +
                $"{FormatPath(Path.GetFullPath(opened))}, and pen can't follow that path to the file git " +
                "would read", hint: "fix its permissions or remove the include, then try again");
        }
        return location;
    }

    /// <summary>
    /// Finds where the file <paramref name="opened"/> names is on disk, walking it as the OS does, and whether a ".."
    /// on the walk comes after a name <paramref name="canBeReplaced"/> holds for or the walk follows a symlink it
    /// holds for.
    /// </summary>
    /// <returns>
    /// Whether the path could be walked (<see cref="HooksPath.WalkRealPath(string, Func{string, bool}, out bool, out
    /// bool, out bool)"/>).
    /// </returns>
    /// <remarks>
    /// The written and real paths are taken on paper where a name is missing, so "missing/../x" is the x beside it,
    /// though the OS can't open that path until missing exists.
    /// </remarks>
    private static bool TryLocate(
        string opened,
        Func<string, bool> canBeReplaced,
        [NotNullWhen(true)] out IncludeLocation? location)
    {
        // As the OS walks it: ".." after a symlink is the parent of where that leads.
        var written = Path.GetFullPath(opened);
        var real = HooksPath.WalkRealPath(
            opened,
            canBeReplaced,
            out _,
            out var undoesReplaceable,
            out var followsReplaceableLink);
        if (real is null)
        {
            location = null;
            return false;
        }
        // No symlink to tell them apart, and a cycle then repeats one name.
        location = new(real == written ? written : opened, written, real, undoesReplaceable, followsReplaceableLink);
        return true;
    }

    /// <summary>
    /// Where an included file is on disk, for a caller that visits each file once.
    /// </summary>
    /// <param name="Path">
    /// The path git reads it by, absolute: as opened, or normalized when no symlink makes the two differ. It keys the
    /// walk, and a relative include in it resolves from there.
    /// </param>
    /// <param name="Written">The full path as written, with "." and ".." taken lexically.</param>
    /// <param name="Real">The real path, as the OS walks it.</param>
    /// <param name="UndoesReplaceable">
    /// Whether a ".." on the walk comes after a name the sandbox could replace, so that it could change where the
    /// ".." leads.
    /// </param>
    /// <param name="FollowsReplaceableLink">
    /// Whether the walk follows a symlink the sandbox could repoint, however the path is spelled.
    /// </param>
    private sealed record IncludeLocation(
        string Path,
        string Written,
        string Real,
        bool UndoesReplaceable,
        bool FollowsReplaceableLink);

    private PenException ThroughSymlink(string configFile, string included) =>
        new($"{FormatPath(configFile)} includes {FormatPath(included)} through a symlink, which pen doesn't " +
            "support: the agent could redirect the include");

    /// <summary>
    /// Tells whether <paramref name="written"/> names <paramref name="real"/> by another spelling alone: other cases,
    /// or other encodings of accented letters, which a file system such as APFS takes for the same name.
    /// </summary>
    private static bool IsOtherSpelling(string written, string real) =>
        string.Equals(Native.NormalizeFormC(written), Native.NormalizeFormC(real), StringComparison.OrdinalIgnoreCase);

    private PenException OtherSpelling(string configFile, string included, string real) =>
        new($"{FormatPath(configFile)} includes {FormatPath(included)}, which this file system takes for " +
            $"{FormatPath(real)}, spelled another way. pen doesn't support that: it protects an included file by the " +
            "name it has",
            hint: "spell the include's path as the file is named, then try again");

    /// <summary>
    /// Refuses an included file, by its real path (spelled from the project or a git dir it's in, where it's in one),
    /// in a git dir the git filter serves where the filter may let the agent write it: in the project's own git dir,
    /// anything but a file directly in it that isn't one of Git's state files (<see cref="IsReadOnlyInOwnGitDir"/>); in
    /// a nested clone's .git or a linked worktree's common dir, anything, as the filter's mount there hides any made
    /// over it.
    /// </summary>
    /// <remarks>Refused whether or not it exists.</remarks>
    private void RefuseIfServed(string configFile, string real)
    {
        if (_ownGitDir is { } own && PathChecks.IsInside(own, real))
        {
            if (IsReadOnlyInOwnGitDir(own, real))
                return;
            throw new PenException($"{FormatPath(configFile)} includes {FormatPath(real)}, in the repo's git dir " +
                $"{FormatPath(own)}, where the git filter lets the agent write it: git keeps its own state there, or " +
                "in the directories in it",
                hint: "move the included file outside the project (or directly into the git dir, under a name git " +
                    "doesn't use), or remove the include, then try again");
        }
        if (Served.FirstOrDefault(gitDir => PathChecks.IsInside(gitDir, real)) is { } served)
        {
            var where = _clones.Contains(served, StringComparer.Ordinal)
                ? $"the nested repo's {FormatPath(served)}"
                : $"the git dir {FormatPath(served)} of a linked worktree's repo";
            throw new PenException($"{FormatPath(configFile)} includes {FormatPath(real)}, in {where}, and pen " +
                "can't keep it read-only there",
                hint: "move the included file out of that repo's .git, or remove the include, then try again");
        }
    }

    /// <summary>
    /// Tells whether the git filter keeps <paramref name="real"/>, in the project's own git dir <paramref name="own"/>,
    /// read-only: it's directly in it, its name is printable ASCII, and isn't one of Git's state files there in any
    /// ASCII case (<see cref="GitStateFiles.IsWritable"/>), since the host's file system may fold case.
    /// </summary>
    /// <remarks>
    /// The filter allows only those names directly in a git dir, and Git's own data in the directories there; a name
    /// that isn't printable ASCII could fold onto one on macOS.
    /// </remarks>
    private static bool IsReadOnlyInOwnGitDir(string own, string real)
    {
        if (real == own || Paths.GetParent(real) != own)
            return false;
        var name = Path.GetFileName(real);
        return name.All(c => c is > ' ' and < '\x7f') && !GitStateFiles.IsWritable(name, ignoreCase: true);
    }

    /// <summary>
    /// Plans a verified read-only mount over an included file the sandbox could write, by its real path spelled from
    /// the project or git dir (<see cref="SpellInSandbox"/>): one directly in the project's own git dir that
    /// <see cref="RefuseIfServed"/> let through, created first if it's missing, which the filter keeps read-only and a
    /// docker session's end check puts back; or, in a docker session, one in the working tree. One in the working tree
    /// is refused in any other session.
    /// </summary>
    /// <remarks>
    /// A read-only mount of one file in the working tree holds only while that file and the directories above it stay
    /// where they are: the agent can rename a directory above it and put another file in its place, and the host
    /// replacing the file (an editor's save) or a directory above it takes the mount away in the agent's container. A
    /// docker session's end check puts the saved file back before Pen runs host Git, and host Git isn't safe while a
    /// docker session runs anyway; any other session promises that it is, so it refuses such an include.
    /// </remarks>
    private void ProtectIncludedFile(string configFile, string real)
    {
        if (_ownGitDir is { } own && PathChecks.IsInside(own, real))
        {
            if (!File.Exists(real))
                CreateIncludedFile(configFile, real);
            RequireNotLink(dir, real);
            _mounts.Add(new(real, ReadOnly: true, Verify: true));
            return;
        }
        if (!checkedAtEnd)
        {
            throw new PenException($"{FormatPath(configFile)} includes {FormatPath(real)}, in the project, where the " +
                "agent could replace it while the session runs (a read-only mount of one file doesn't hold when the " +
                "file or a directory above it is replaced or renamed), so git on this machine could read config the " +
                "agent wrote",
                hint: "move the included file outside the project, or remove the include, then try again (a --docker " +
                    "session, whose end puts the file back, accepts it)");
        }
        if (!File.Exists(real))
        {
            throw new PenException($"{FormatPath(configFile)} includes {FormatPath(real)}, which " +
                "doesn't exist: the agent could create it, and git on this machine would read " +
                "it as config", hint: "create it (it can be empty) or remove the include, then try again");
        }
        RequireNotLink(dir, real);
        _mounts.Add(new(real, ReadOnly: true, Verify: true));
    }

    /// <summary>
    /// Spells <paramref name="path"/> from the sandbox directory it's at or inside, the project or
    /// <paramref name="common"/> (the project's git dir), which the sandbox can write.
    /// </summary>
    /// <returns>The path from that directory, or null if it's in neither.</returns>
    /// <remarks>
    /// <para>
    /// A path spelled inside one is taken as it's spelled. Any other is compared by identity
    /// (<see cref="GitDirLinkCheck.Identify"/>): each directory on its way down, as far as the first one that's
    /// missing, a symlink or not a directory, and the deepest that is the project or git dir gives the spelling,
    /// followed by the rest of the path as written. realpath(3) leaves a macOS firmlink as written, so
    /// /System/Volumes/Data/Users/x is /Users/x, and a file system that folds case takes another case of a name for
    /// the same directory; on Linux, without either, only a bind mount differs from the spelling.
    /// </para>
    /// <para>
    /// Nothing past a symlink is compared: a path spelled outside that a symlink outside leads in is outside, as
    /// its spelling says. Where it leads is its real path, which callers look at too.
    /// </para>
    /// </remarks>
    private string? SpellInSandbox(string common, string path)
    {
        if (PathChecks.IsInside(dir, path) || PathChecks.IsInside(common, path))
            return path;
        var roots = new[] { dir, common }
            .Select(root => (Root: root, Id: GitDirLinkCheck.Identify(root)))
            .Where(root => root.Id is not null)
            .ToList();
        var names = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? spelled = null;
        var prefix = "";
        for (var i = 0; i < names.Length; i++)
        {
            prefix += "/" + names[i];
            if (!Directory.Exists(prefix) || PathChecks.IsLink(prefix))
                break;
            var id = GitDirLinkCheck.Identify(prefix);
            if (roots.FirstOrDefault(root => root.Id == id).Root is { } root)
                spelled = string.Join('/', [root, .. names[(i + 1)..]]);
        }
        return spelled;
    }

    /// <summary>
    /// Whether the sandbox could replace what's at <paramref name="path"/>, a name looked up on the walk to an
    /// included file: it's inside the project or <paramref name="common"/> however it's spelled
    /// (<see cref="SpellInSandbox"/>), and not either of those (mount points) or <paramref name="includingDir"/>, the
    /// including file's real directory spelled the same way, or one of its ancestors.
    /// </summary>
    /// <remarks>
    /// The including file's directory and the ones above it inside the sandbox are pinned. It's in a git dir the git
    /// filter serves, which refuses the agent's renames of the directories that hold config there; or, in a docker
    /// session, it's a verified mount in the working tree, and the session-end check renames aside a symlink in place
    /// of any directory from the project down to it before any host git runs (<see cref="ProtectedFileRestore"/>), and
    /// quarantines what containers in Docker-in-Docker could make in a git dir past the filter (a module repo no
    /// session listed, a config.worktree nothing vouches for).
    /// </remarks>
    private bool CanBeReplaced(string common, string includingDir, string path) =>
        SpellInSandbox(common, path) is { } inside && inside != dir && inside != common &&
        !PathChecks.IsInside(inside, includingDir);

    /// <summary>Creates a missing included file in the git dir empty, so that it can be mounted.</summary>
    /// <exception cref="PenException">It can't be created.</exception>
    private void CreateIncludedFile(string configFile, string real)
    {
        try
        {
            Directory.CreateDirectory(Paths.GetParent(real));
            File.WriteAllText(real, "");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PenException($"{FormatPath(configFile)} includes {FormatPath(real)}, " +
                "which pen can't create to protect it (a parent is a file, the name is too " +
                "long, or it's not writable)", hint: "remove it or the include in it, then try again");
        }
    }

    /// <summary>
    /// Creates <paramref name="path"/> empty if it's missing, refusing a symlink or a directory there.
    /// </summary>
    private void EnsureFile(string path)
    {
        RequireNotLink(dir, path);
        if (Directory.Exists(path))
            throw new PenException($"{FormatPath(path)} is a directory, not a file");
        if (!File.Exists(path))
            File.WriteAllText(path, "");
    }

    /// <summary>
    /// Formats <paramref name="path"/> for a message, relative to the project dir
    /// (<see cref="PathChecks.FormatPath"/>).
    /// </summary>
    private string FormatPath(string path) => PathChecks.FormatPath(dir, path);

    /// <summary>
    /// Creates <paramref name="path"/> as a directory to be mounted, refusing a symlink or a file there.
    /// </summary>
    internal static void EnsureDirectory(string dir, string path)
    {
        RequireNotLink(dir, path);
        if (File.Exists(path))
        {
            throw new PenException($"{PathChecks.FormatPath(dir, path)} is a file, not a " +
                "directory: pen needs to mount it read-only as a directory");
        }

        Directory.CreateDirectory(path);
    }

    /// <summary>Refuses a symlink at <paramref name="path"/>, which Pen has to mount read-only.</summary>
    internal static void RequireNotLink(string dir, string path)
    {
        if (PathChecks.IsLink(path))
        {
            throw new PenException($"{PathChecks.FormatPath(dir, path)} is a symlink, which " +
                "pen doesn't support here: it has to mount it read-only");
        }
    }
}
