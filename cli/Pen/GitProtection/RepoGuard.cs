using Pen.Platform;
using Pen.Projects;
using Pen.Shared.Git;

namespace Pen.GitProtection;

/// <summary>Refuses repo layouts the sandbox can't protect, and plans the mounts that protect the rest.</summary>
/// <remarks>
/// The mounts keep the agent from changing what host git runs.
/// Everything here reads files directly and never runs git, since the agent may have planted git config and hooks.
/// </remarks>
internal static class RepoGuard
{
    /// <summary>How many paths a message lists before "… and N more".</summary>
    internal const int MaxListed = 10;

    /// <summary>The warning that the repo's git dir may fold case.</summary>
    internal const string CaseWarning = "this repo's git dir isn't known to be case-sensitive, " +
        "so read-only protection of single files in it may not hold: the agent could change .git/config " +
        "by writing .git/CONFIG. Don't run git in this repo on this machine until the session ends";

    /// <summary>Refuses a project whose git config and hooks the sandbox can't protect.</summary>
    /// <param name="dir">The project dir, a real path.</param>
    /// <returns>
    /// The repos cloned inside the project that the git filter may serve (<see cref="IsServableShape"/>), whose own
    /// checks are <see cref="Sessions.NestedExports.Plan"/>'s; and the linked worktrees inside it of repos outside it
    /// (<see cref="IsOutsideWorktree"/>), whose own checks are <see cref="Sessions.WorktreeExports.Plan"/>'s.
    /// </returns>
    /// <exception cref="PenException">The first problem found, in the order the checks run.</exception>
    /// <remarks>
    /// <para>
    /// Refused: a symlinked .git; a .git file that isn't a validated linked worktree, or a worktree of a bare repo;
    /// a git dir Pen can't list; a commondir in it; module repos it can't read; names that aren't valid UTF-8; a
    /// directory it can enter but not list; any repo inside the project but a plain clone or a linked worktree of a
    /// repo outside it; a repo anywhere in the git
    /// dir where git keeps none (<see cref="RepoScan.ScanGitDir"/>); and a symlink in the project, of any name, that
    /// leads into the git dir, or would once a directory it names is made (<see cref="GitDirLinkCheck"/>).
    /// </para>
    /// <para>
    /// A linked worktree of a non-bare main checkout is accepted when its .git file validates
    /// (<see cref="RepoScan.ResolveWorktree"/>); the main repo's git dir then gets the same checks as a main
    /// checkout's own. Submodules are accepted when their repos are kept in that git dir (modules/), so their
    /// checkouts have .git files that <see cref="RepoScan.ScanNested"/> validates; one with its own .git dir
    /// is refused like any nested repo, with advice to absorb it.
    /// </para>
    /// </remarks>
    public static StartCheck CheckAtStart(string dir)
    {
        var git = Path.Combine(dir, ".git");
        var common = ResolveCheckableGitDir(dir, git);
        RequireNoCommondir(dir, common);
        var modules = RepoScan.ScanModules(common);
        RequireReadableModules(dir, modules);
        // Defence in depth: ResolveModuleCheckout already rejects a checkout whose gitdir resolves through a symlink
        // (it requires the gitdir's real path to be the path it reads as), and planning the mounts refuses the symlink.
        var moduleRepos = modules.Repos.Where(repo => !PathChecks.IsLink(repo)).ToList();
        var scan = RepoScan.ScanNested(dir, common, moduleRepos, tryMakeListable: null);
        var inGitDir = RepoScan.ScanGitDir(common, moduleRepos, tryMakeListable: null);
        RequireDecodableNames(dir, common, modules, scan, inGitDir);
        RequireListable(dir, scan, inGitDir);
        var clones = scan.Repos.Where(repo => IsServableShape(dir, repo)).ToList();
        List<LinkedWorktree> worktrees = [];
        List<NestedRepo> refused = [];
        foreach (var repo in scan.Repos.Except(clones))
        {
            if (IsOutsideWorktree(dir, repo, clones) is { } worktree)
                worktrees.Add(worktree);
            else
                refused.Add(repo);
        }
        RequireNoNestedRepos(dir, git, refused, clones);
        RequireNoGitDirRepos(dir, common, inGitDir.Repos);
        RequireNoGitDirLinks(dir, scan.GitDirLinks, scan.UntracedLinks);
        return new(clones, worktrees);
    }

    /// <summary>
    /// Validates a repo inside the project as a linked worktree the git filter may serve with its common dir: a .git
    /// file by that name (<see cref="RepoScan.ResolveLinkedWorktree"/>) whose common dir is a main checkout's .git
    /// outside the project, not a submodule's checkout by any .gitmodules on the way to it, and not inside a clone or
    /// something Pen quarantined.
    /// </summary>
    /// <param name="dir">The project dir.</param>
    /// <param name="repo">The repo, as <see cref="RepoScan.ScanNested"/> found it.</param>
    /// <param name="clones">The plain clones the git filter serves, where it serves no worktree.</param>
    /// <returns>The worktree, or null when it isn't one of those.</returns>
    internal static LinkedWorktree? IsOutsideWorktree(string dir, NestedRepo repo, IReadOnlyList<NestedRepo> clones)
    {
        if (repo.Kind != NestedKind.GitFile || Path.GetFileName(repo.Path) != ".git"
            || IsInQuarantine(dir, repo.RepoDir) || IsSubmodulePath(dir, repo.RepoDir)
            || clones.Any(clone => PathChecks.IsInside(clone.RepoDir, repo.RepoDir)))
        {
            return null;
        }
        return RepoScan.ResolveLinkedWorktree(repo.Path, dir) is { } worktree
            && !PathChecks.IsInside(dir, worktree.CommonDir)
            && IsMainCheckoutGitDir(worktree.CommonDir)
                ? worktree
                : null;
    }

    /// <summary>
    /// Tells whether a repo inside the project has the shape of a clone the git filter may serve: a .git directory
    /// by that name, not a submodule's by any .gitmodules on the way to it, and not inside something Pen quarantined.
    /// </summary>
    /// <param name="dir">The project dir.</param>
    /// <param name="repo">The repo, as <see cref="RepoScan.ScanNested"/> found it.</param>
    internal static bool IsServableShape(string dir, NestedRepo repo) =>
        IsCloneShape(dir, repo) && !IsSubmodulePath(dir, repo.RepoDir);

    /// <summary>
    /// Tells whether a repo inside the project looks like a clone: a .git directory by that name, not inside
    /// something Pen quarantined.
    /// </summary>
    /// <param name="dir">The project dir.</param>
    /// <param name="repo">The repo, as <see cref="RepoScan.ScanNested"/> found it.</param>
    internal static bool IsCloneShape(string dir, NestedRepo repo) =>
        repo.Kind == NestedKind.GitDir
        && Path.GetFileName(repo.Path) == ".git"
        && !IsInQuarantine(dir, repo.RepoDir);

    /// <summary>Finds the project's common git dir, refusing one Pen can't check.</summary>
    /// <returns>
    /// The common git dir, which needn't exist: <paramref name="git"/> unless that's a worktree's file.
    /// </returns>
    private static string ResolveCheckableGitDir(string dir, string git)
    {
        if (PathChecks.IsLink(git))
        {
            throw new PenException($"{PathChecks.FormatPath(dir, git)} is a symlink, which " +
                "pen doesn't support: run pen in the repo it points to");
        }

        var common = git;
        if (File.Exists(git))
            common = CheckWorktree(dir, git);
        if (Directory.Exists(common) && !Native.CanList(common))
        {
            throw new PenException($"refusing to run in {Out.Field(dir)}: pen can't read " +
                $"{PathChecks.FormatPath(dir, common)}, so it can't protect it",
                hint: "fix its permissions, then try again");
        }

        return common;
    }

    /// <summary>Refuses a commondir in the common git dir.</summary>
    /// <remarks>It makes git read config and hooks from another directory, and a normal repo never has one.</remarks>
    private static void RequireNoCommondir(string dir, string common)
    {
        var commondir = Path.Combine(common, "commondir");
        if (PathChecks.ExistsOrIsLink(commondir))
        {
            throw new PenException($"{PathChecks.FormatPath(dir, commondir)} exists, which a normal repo never " +
                "has: it makes git read config and hooks from another directory",
                hint: "inspect it and remove it, then try again");
        }
    }

    /// <summary>
    /// Refuses directories holding submodule repos that Pen can't read, since it can't protect what's in them.
    /// </summary>
    private static void RequireReadableModules(string dir, ModuleScan modules)
    {
        var unreadable = modules.UnreadableDirs;
        if (unreadable.Count > 0)
        {
            throw new PenException($"refusing to run in {Out.Field(dir)}: pen can't read these " +
                "directories where git keeps submodule repos, so it can't protect what's in them:",
                details: [.. unreadable.Select(u => PathChecks.FormatPath(dir, u))],
                hint: "fix their permissions or remove them, then try again");
        }
    }

    /// <summary>Refuses names in the git dir, its module repos or the tree that aren't valid UTF-8.</summary>
    /// <remarks>
    /// Pen can't look inside them, though git on this machine can still enter them and run what's there. The walk of
    /// the git dir meets the names the module walk reports too, so each is listed once.
    /// </remarks>
    private static void RequireDecodableNames(
        string dir,
        string common,
        ModuleScan modules,
        NestedScan scan,
        NestedScan inGitDir)
    {
        var badNames = modules.BadNames.Concat(inGitDir.BadNames).Concat(scan.BadNames)
            .DistinctBy(n => n.DisplayPath, StringComparer.Ordinal).ToList();
        if (badNames.Count == 0)
            return;
        var command = "";
        if (badNames.Any(n => !n.EndsInNewline))
            command = ": cd to its directory and run mv -- \"$(printf 'NAME')\" new-name, with NAME as shown";
        List<string> details = [.. FormatBadNames(dir, badNames)];
        // A repo renamed there would be adopted as a submodule's at the next start.
        if (modules.BadNames.Count > 0)
        {
            details.Add($"inspect any under {PathChecks.FormatPath(dir, common)} first and prefer removing them: " +
                "a repo renamed there is trusted as a submodule's repo at the next start");
        }

        throw new PenException($"refusing to run in {Out.Field(dir)}: these names aren't " +
            "valid UTF-8, so pen can't look inside them, though git on this machine can " +
            "still enter them and run what's there (shown with octal escapes):",
            details: details,
            hint: "rename or remove each, then try again" + command);
    }

    /// <summary>Refuses directories in the git dir or the tree that can be entered but not listed.</summary>
    /// <remarks>Git on this machine can still enter them, so Pen can't see a repo inside one.</remarks>
    private static void RequireListable(string dir, NestedScan scan, NestedScan inGitDir)
    {
        var unlistable = inGitDir.UnlistableDirs.Concat(scan.UnlistableDirs).ToList();
        if (unlistable.Count == 0)
            return;
        var listed = CappedList.FormatLines(unlistable, MaxListed, u => PathChecks.FormatPath(dir, u));
        throw new PenException($"refusing to run in {Out.Field(dir)}: pen can't list these directories, " +
            "though git on this machine can still enter them, so it can't see a repo inside one:",
            details: listed,
            hint: "fix their permissions (chmod u+rx) or remove them, then try again");
    }

    /// <summary>
    /// Refuses the repos inside the project the git filter can't serve, whose config and hooks Pen can't protect. The
    /// project's .git decides the message's wording.
    /// </summary>
    /// <param name="dir">The project dir.</param>
    /// <param name="git">Its .git.</param>
    /// <param name="nested">The repos refused.</param>
    /// <param name="clones">The plain clones left to the git filter, for the wording of a .git file in one.</param>
    private static void RequireNoNestedRepos(
        string dir, string git, List<NestedRepo> nested, IReadOnlyList<NestedRepo> clones)
    {
        if (nested.Count == 0)
            return;
        // Only the repos listed are looked at for the advice; any not listed may be other repos.
        var shown = nested.Take(MaxListed).ToList();
        var submodules = shown.Where(repo => repo.Kind == NestedKind.GitDir && IsSubmodulePath(dir, repo.RepoDir))
            .ToHashSet(ReferenceEqualityComparer.Instance);
        var anySubmodule = submodules.Count > 0;
        var anyQuarantined = shown.Any(repo => IsInQuarantine(dir, repo.RepoDir));
        var anyOther = nested.Count > MaxListed
            || shown.Any(repo => !submodules.Contains(repo) && !IsInQuarantine(dir, repo.RepoDir));
        var listed = CappedList.FormatLines(nested, MaxListed, repo =>
        {
            var kind = submodules.Contains(repo)
                ? " (a submodule with its own .git dir)"
                : DescribeInClone(dir, repo, clones) ?? NestedRepoWording.DescribeRefused(repo.Kind);
            return PathChecks.FormatPath(dir, repo.RepoDir) + kind;
        });
        List<string> advice = [];
        if (anySubmodule)
        {
            advice.Add("for a submodule, run git submodule absorbgitdirs here on this machine: " +
                "it moves the submodule's .git dir into this repo's, where pen can protect it");
        }

        if (anyQuarantined)
            advice.Add(QuarantineAdvice);
        if (anyOther)
        {
            advice.Add("pen serves a repo inside the project only as a plain clone (a .git dir, with no submodules " +
                "of its own) or a linked worktree of a repo outside the project: run pen in each repo instead");
        }
        throw CreateListingRefusal(FormatNestedHeading(dir, git), listed, advice);
    }

    /// <summary>
    /// Words a .git file inside a plain clone, which is a submodule's checkout or a linked worktree of it, or null for
    /// any other repo.
    /// </summary>
    private static string? DescribeInClone(string dir, NestedRepo repo, IReadOnlyList<NestedRepo> clones)
    {
        if (repo.Kind != NestedKind.GitFile)
            return null;
        var clone = clones
            .Where(clone => clone.RepoDir != repo.RepoDir && PathChecks.IsInside(clone.RepoDir, repo.RepoDir))
            .MaxBy(clone => clone.RepoDir.Length);
        return clone is null
            ? null
            : $" (a .git file in the nested repo {PathChecks.FormatPath(dir, clone.RepoDir)}, which pen serves only " +
                "without submodules or worktrees of its own)";
    }

    /// <summary>Refuses repos in the git dir where git keeps none (<see cref="RepoScan.ScanGitDir"/>).</summary>
    /// <remarks>
    /// Only the repos listed are looked at for the advice: one in refs/ or logs/ is made by ref names, which
    /// renaming fixes, and a worktree entry may be a stale one, which git can tidy.
    /// </remarks>
    private static void RequireNoGitDirRepos(string dir, string common, IReadOnlyList<NestedRepo> found)
    {
        if (found.Count == 0)
            return;
        var shown = found.Take(MaxListed).ToList();
        var anyRefs = shown.Any(IsMadeByRefNames);
        var anyEntry = shown.Any(repo => repo is { Region: GitDirRegion.WorktreeEntry, Kind: NestedKind.Bare });
        var anyQuarantined = shown.Any(repo => IsInQuarantine(common, repo.RepoDir));
        var listed = CappedList.FormatLines(found, MaxListed, repo =>
        {
            var kind = IsMadeByRefNames(repo)
                ? " (ref names that lay it out as a git dir)"
                : NestedRepoWording.DescribeRefusedInGitDir(repo);
            return PathChecks.FormatPath(dir, repo.RepoDir) + kind;
        });
        List<string> advice = [];
        if (anyRefs)
        {
            advice.Add("those in refs/ or logs/ are ref names that git takes for a repo's layout (a branch " +
                "named HEAD beside ones under objects/ and refs/, say): rather than removing them, rename those " +
                "branches or refs");
        }
        if (anyEntry)
        {
            advice.Add("a worktree entry whose commondir leads elsewhere may be a stale one: git worktree " +
                "prune removes an entry whose worktree is gone, and git worktree repair mends one whose worktree " +
                "moved");
        }
        if (anyQuarantined)
            advice.Add(QuarantineAdvice);
        advice.Add(anyRefs || anyEntry
            ? "inspect any others and remove them, then try again"
            : "inspect each and remove it, then try again");
        throw CreateListingRefusal($"refusing to run in {Out.Field(dir)}: its git dir has repos where git " +
            "keeps none, whose config and hooks pen can't protect, and git run in their directories (through a " +
            "symlink, say) would use them:", listed, advice);
    }

    /// <summary>Whether a repo in the git dir is laid out by ref names, in refs/ or logs/.</summary>
    private static bool IsMadeByRefNames(NestedRepo repo) =>
        repo is { Region: GitDirRegion.Refs, Kind: NestedKind.Bare };

    /// <summary>
    /// Refuses symlinks in the tree that lead into the git dir, or would once a directory they name is made, and
    /// those Pen can't tell lead elsewhere (<see cref="GitDirLinkCheck"/>).
    /// </summary>
    /// <remarks>Git run through one starts in the git dir, where the sandbox could put a repo for it to use.</remarks>
    private static void RequireNoGitDirLinks(string dir, IReadOnlyList<string> links, IReadOnlyList<string> untraced)
    {
        if (links.Count == 0 && untraced.Count == 0)
            return;
        const string Untraced = " (a directory on the way can't be searched, or a target can't be read or isn't " +
            "valid UTF-8), so they may lead into its git dir, where git run through one would use any repo the " +
            "sandbox puts there:";
        var headline = $"refusing to run in {Out.Field(dir)}: ";
        List<string> details = [];
        if (links.Count > 0)
        {
            headline += "these symlinks lead into its git dir (or would, once a directory they name is made), so " +
                "git run through one would use any repo the sandbox puts there:";
            details.AddRange(CappedList.FormatLines(links, MaxListed, link => PathChecks.FormatPath(dir, link)));
        }
        if (untraced.Count > 0)
        {
            var untracedLines = CappedList.FormatLines(untraced, MaxListed, link => PathChecks.FormatPath(dir, link));
            if (links.Count > 0)
            {
                details.Add("and pen can't tell where these lead" + Untraced);
                details.AddRange(untracedLines.Select(line => "  " + line));
            }
            else
            {
                headline += "pen can't tell where these symlinks lead" + Untraced;
                details.AddRange(untracedLines);
            }
        }
        throw new PenException(headline, details: details, hint: "remove them, then try again");
    }

    /// <summary>The advice for a repo found in something Pen quarantined (<see cref="IsInQuarantine"/>).</summary>
    private const string QuarantineAdvice = "those under a name holding " + GitQuarantine.Suffix +
        " are inside what pen put aside at the end of an earlier session (a repo in it was left intact): " +
        "inspect them and remove them";

    /// <summary>
    /// Makes the refusal of what <paramref name="listed"/> names: the last of <paramref name="advice"/> is the hint,
    /// and any before it follow the list as details.
    /// </summary>
    private static PenException CreateListingRefusal(
        string headline, IReadOnlyList<string> listed, List<string> advice) =>
        new(headline, details: [.. listed, .. advice.SkipLast(1)], hint: advice.Count > 0 ? advice[^1] : null);

    /// <summary>
    /// Whether <paramref name="repoDir"/> is inside something Pen quarantined: a component of its path below
    /// <paramref name="dir"/> holds <see cref="GitQuarantine.Suffix"/>, which Pen adds when it moves a thing aside
    /// (with -2, -3, … after it when the name is taken).
    /// </summary>
    /// <remarks>Components above <paramref name="dir"/>, should the repo be outside it, don't count.</remarks>
    private static bool IsInQuarantine(string dir, string repoDir) =>
        Path.GetRelativePath(dir, repoDir).Split('/').SkipWhile(part => part == "..")
            .Any(part => part.Contains(GitQuarantine.Suffix, StringComparison.Ordinal));

    /// <summary>Formats the first line of the nested-repo refusal, worded for a repo or a plain directory.</summary>
    private static string FormatNestedHeading(string dir, string git)
    {
        if (Directory.Exists(git))
        {
            return $"refusing to run in {dir}: it has other git repos inside it, " +
                "whose config and hooks pen can't protect:";
        }

        return $"refusing to run in {dir}: it contains git repos, whose config and hooks pen can't protect:";
    }

    /// <summary>Formats the first few of <paramref name="names"/> for a message, and how many more there are.</summary>
    /// <returns>One line per name listed, without indent, then "… and N more" if any weren't.</returns>
    internal static IReadOnlyList<string> FormatBadNames(string dir, IReadOnlyList<BadName> names) =>
        CappedList.FormatLines(names, MaxListed, n => PathChecks.FormatPath(dir, n.DisplayPath) + (n.EndsInNewline
            ? " (it ends in a newline, so no command can name it here: rename it by hand)" : ""));

    /// <summary>
    /// Whether <paramref name="repoDir"/> is a submodule's checkout by the .gitmodules of the project or of a
    /// directory between it and the checkout (a nested submodule's superproject): one lists it as a
    /// submodule.*.path.
    /// </summary>
    /// <remarks>
    /// For the refusal's advice, and to refuse such a repo rather than serve it as a clone: a forged entry only refuses
    /// a session or changes the wording.
    /// </remarks>
    internal static bool IsSubmodulePath(string dir, string repoDir) =>
        Paths.EnumerateAncestors(repoDir)
            .TakeWhile(super => PathChecks.IsInside(dir, super))
            .Any(super => ListsSubmodulePath(super, repoDir));

    /// <summary>
    /// Whether <paramref name="super"/>'s own .gitmodules lists <paramref name="repoDir"/> as a path.
    /// </summary>
    private static bool ListsSubmodulePath(string super, string repoDir)
    {
        var gitmodules = Path.Combine(super, ".gitmodules");
        if (!File.Exists(gitmodules) || PathChecks.IsLink(gitmodules))
            return false;
        var relative = Path.GetRelativePath(super, repoDir);
        // No advice from a file that can't be read.
        return GitConfigReader.TryParseFile(gitmodules, out var entries, out _, out _) && entries.Any(e =>
            e.Section == "submodule" && e.Key == "path" && e.Value.TrimEnd('/') == relative);
    }

    /// <summary>
    /// Finds the common git dir of the linked worktree <paramref name="dir"/> whose .git file is
    /// <paramref name="git"/>.
    /// </summary>
    /// <returns>The main checkout's .git.</returns>
    /// <exception cref="PenException">
    /// The .git file doesn't validate (a submodule's checkout, or a forged one), or it's a worktree of a bare repo,
    /// which has no main checkout to share Pen's state with.
    /// </exception>
    private static string CheckWorktree(string dir, string git)
    {
        var common = RepoScan.ResolveLinkedWorktree(git, dir)?.CommonDir
            ?? throw new PenException(".git is a file that isn't a valid linked worktree (a " +
                "submodule's checkout, or a worktree whose entry in the main repo is missing or " +
                "moved), which pen doesn't support. For a submodule, run pen in the repo that " +
                "has it; for a worktree, git worktree repair in the main checkout may fix it");
        // ResolveLinkedWorktree requires the path to be real already; this is belt and braces.
        if (PathChecks.IsLink(common) || !Directory.Exists(common) || Native.RealPath(common) != common)
        {
            throw new PenException($"this worktree's git dir {Out.Field(common)} " +
                "isn't a real directory, which pen doesn't support");
        }

        if (!IsMainCheckoutGitDir(common))
        {
            throw new PenException($"this is a worktree of the bare repo {Out.Field(common)}, " +
                "which pen doesn't support: run pen in a worktree of a repo with a main checkout");
        }

        return common;
    }

    /// <summary>
    /// Whether <paramref name="common"/> is a non-bare main checkout's .git: named .git, a directory, and not
    /// core.bare.
    /// </summary>
    internal static bool IsMainCheckoutGitDir(string common)
    {
        if (Path.GetFileName(common) != ".git" || !Directory.Exists(common))
            return false;
        // Reads only the common config, not config.worktree (git also reads core.bare there when
        // extensions.worktreeConfig is on); one the agent planted is quarantined by the session-end check.
        // Only core.bare itself: git ignores a bare key in a subsection such as [core "x"].
        var bare = GitConfigFile.FindLast(GitConfigReader.ParseFile(Path.Combine(common, "config")), "core", "bare");
        return bare is null || !GitConfigFile.IsTrue(bare);
    }

    /// <summary>
    /// Warns once if the repo's common git dir may fold case, by <paramref name="probe"/>
    /// (<see cref="PathChecks.MayFoldCase(string)"/> in production). A plain directory has no git dir to probe.
    /// </summary>
    /// <remarks>
    /// The common git dir is where config and hooks are, for a linked worktree too. On a folding file system the
    /// agent could change .git/config by writing .git/CONFIG, past its single-file mount. This warns on every
    /// session and blocks nothing.
    /// </remarks>
    internal static void WarnIfCaseMayFold(Project project, Action<string> warn, Func<string, bool> probe)
    {
        if (project.CommonGitDir is { } common && probe(common))
            warn(CaseWarning);
    }
}

/// <summary>What <see cref="RepoGuard.CheckAtStart"/> left to the git filter to serve.</summary>
/// <param name="Clones">The repos cloned inside the project (<see cref="RepoGuard.IsServableShape"/>).</param>
/// <param name="Worktrees">
/// The linked worktrees inside the project of repos outside it (<see cref="RepoGuard.IsOutsideWorktree"/>).
/// </param>
internal sealed record StartCheck(IReadOnlyList<NestedRepo> Clones, IReadOnlyList<LinkedWorktree> Worktrees)
{
    /// <summary>Gets a check that left nothing to serve.</summary>
    public static StartCheck None { get; } = new([], []);
}
