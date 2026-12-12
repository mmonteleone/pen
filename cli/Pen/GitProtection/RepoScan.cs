using Pen.Platform;
using Pen.Shared.Git;
using Pen.Shared.Text;

namespace Pen.GitProtection;

/// <summary>Finds the repos inside a project and the submodule repos in a git dir, without running git.</summary>
/// <remarks>
/// The nested-repo scan is shared by the start-of-session refusal and the session-end check. It only lists names
/// (one readdir per directory) and never follows symlinks, so a large node_modules stays well under a second.
/// </remarks>
internal static class RepoScan
{
    /// <summary>
    /// Scans the tree below <paramref name="root"/> for repos, plus a bare layout in the root itself, and for symlinks
    /// into the git dir, by the rules of <see cref="NestedWalk"/>.
    /// </summary>
    /// <param name="root">The project dir, a real path. Its own .git is the project's and is skipped.</param>
    /// <param name="commonGitDir">
    /// The project's common git dir (root/.git, or for a linked worktree the main checkout's): worktrees of it below
    /// the root are the project's own.
    /// </param>
    /// <param name="moduleRepos">
    /// The module repos whose checkouts are the project's own too (see <see cref="ResolveModuleCheckout"/>).
    /// </param>
    /// <param name="tryMakeListable">
    /// If given, gets each directory that can be entered but not listed, or that this user owns and can't enter, and
    /// returns whether it changed its mode, after which the listing is tried again.
    /// </param>
    /// <param name="from">
    /// Where to walk from instead of the root: directories below it, such as a nested .git directory just moved
    /// aside, whose contents the walk that found it didn't enter.
    /// </param>
    /// <param name="trustWorktrees">
    /// Whether a .git file that's a worktree of <paramref name="commonGitDir"/> is the project's own; false where that
    /// git dir isn't the one the session started with any more, since a worktree's record there is whoever's is at its
    /// path now, so every such file is noted.
    /// </param>
    /// <remarks>
    /// Host git could run in a repo in a directory that can't be listed, so callers must not treat the scan as
    /// complete when there are any (<see cref="NestedScan.UnlistableDirs"/>).
    /// </remarks>
    public static NestedScan ScanNested(
        string root,
        string commonGitDir,
        IReadOnlyCollection<string> moduleRepos,
        Func<string, bool>? tryMakeListable,
        IEnumerable<string>? from = null,
        bool trustWorktrees = true)
    {
        var modules = new HashSet<string>(moduleRepos, StringComparer.Ordinal);
        var links = GitDirLinkCheck.ForProject(root, commonGitDir);
        var worktreesOf = trustWorktrees ? commonGitDir : null;
        return new NestedWalk(root, commonGitDir, worktreesOf, modules, tryMakeListable, links).Run(from ?? [root]);
    }

    /// <summary>
    /// Scans all of <paramref name="gitDir"/> for repos where git keeps none: anything that makes git, run from a
    /// directory in it, use a repo other than the git dir's own.
    /// </summary>
    /// <param name="gitDir">The common git dir.</param>
    /// <param name="moduleRepos">
    /// The module repos kept in it, which are its own (<see cref="FindModuleRepos"/>).
    /// </param>
    /// <param name="tryMakeListable">As for <see cref="ScanNested"/>.</param>
    /// <param name="from">
    /// Where to walk from instead of the git dir: directories in it, such as a .git directory just moved aside.
    /// </param>
    /// <returns>What <see cref="ScanNested"/> returns, with no symlinks.</returns>
    /// <remarks>
    /// Git started in a directory looks there for a .git, then takes the directory itself for a git dir if it has the
    /// layout (is_git_directory), then repeats in each parent. Started inside a git dir, it uses the git dir's own
    /// repo only if nothing is put in the way. So a .git anywhere in the git dir is a repo, under the same rules as in
    /// <see cref="ScanNested"/>: a .git file that's a validated worktree of the git dir (git-subrepo makes those under
    /// tmp/) or a known submodule's checkout is allowed. A directory with a git dir's layout is a repo unless it's one
    /// of the git dir's own (<see cref="NestedWalk.IsOwnGitDir"/>). Nothing in the git dir is skipped
    /// (<see cref="NestedWalk"/>).
    /// </remarks>
    public static NestedScan ScanGitDir(
        string gitDir,
        IReadOnlyCollection<string> moduleRepos,
        Func<string, bool>? tryMakeListable,
        IEnumerable<string>? from = null)
    {
        var modules = new HashSet<string>(moduleRepos, StringComparer.Ordinal);
        return new NestedWalk(gitDir, gitDir, gitDir, modules, tryMakeListable, links: null).Run(from ?? [gitDir]);
    }

    private static bool HasReplacement(string name) => name.Contains('\uFFFD');

    private static bool IsNamed(string name, string wanted) =>
        name.Equals(wanted, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Finds the common git dir of the linked worktree whose .git file is <paramref name="gitFile"/>.
    /// </summary>
    /// <returns>
    /// The common git dir (the main checkout's .git, or a bare repo), or null unless it has exactly the layout
    /// `git worktree add` makes:
    /// <list type="bullet">
    /// <item>the file says "gitdir: &lt;common&gt;/worktrees/&lt;name&gt;", and that's where git resolves it: the
    /// real path of the value as written is that path, with no symlink in it;</item>
    /// <item>&lt;name&gt;/commondir is "../..";</item>
    /// <item>&lt;name&gt;/gitdir points back to this .git file.</item>
    /// </list>
    /// </returns>
    /// <remarks>This reads the files directly and never runs git.</remarks>
    internal static string? ResolveWorktree(string gitFile)
    {
        try
        {
            if (PathChecks.IsLink(gitFile))
                return null;
            var entry = ReadGitFileTarget(gitFile, requireReal: true);
            if (entry is null)
                return null;
            var worktrees = Path.GetDirectoryName(entry);
            if (worktrees is null || Path.GetFileName(worktrees) != "worktrees")
                return null;
            var common = Path.GetDirectoryName(worktrees);
            if (common is null || common == "/")
                return null;
            if (ReadPathFile(Path.Combine(entry, "commondir"), "") != "../..")
                return null;
            return PointsBackTo(entry, gitFile) ? common : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Validates the linked worktree whose .git file is <paramref name="gitFile"/>, in the project
    /// <paramref name="projectDir"/>, as <see cref="ResolveWorktree"/> does, but taking a gitdir reached through one
    /// symlink outside the project too, as workspace tools make to keep the .git file's path stable.
    /// </summary>
    /// <param name="gitFile">The .git file.</param>
    /// <param name="projectDir">The project dir, a real path: no symlink on the way may be in it.</param>
    /// <returns>
    /// The worktree, or null unless it has the layout <see cref="ResolveWorktree"/> takes, or this one: the file says
    /// "gitdir: &lt;link&gt;", where &lt;link&gt; is a symlink, in a real directory outside the project that doesn't
    /// hold the project either, whose target is the real path of &lt;common&gt;/worktrees/&lt;name&gt;, an entry whose
    /// commondir is "../.." and whose gitdir file points back to this .git file.
    /// </returns>
    /// <remarks>
    /// The agent can't reach a symlink outside the project, so it can't repoint one; inside it could, and host Git
    /// would follow it to a git dir the agent made. Only one symlink, at the path's end: a symlink on the way to it,
    /// or in its target, would be another the agent might reach, and so would one a ".." after a name goes back up
    /// from, so neither the gitdir nor the target has one. This reads the files directly and never runs git.
    /// </remarks>
    internal static LinkedWorktree? ResolveLinkedWorktree(string gitFile, string projectDir)
    {
        try
        {
            if (PathChecks.IsLink(gitFile))
                return null;
            var content = ReadPathText(gitFile);
            var gitdir = ReadPathFile(gitFile, "gitdir: ");
            if (content is null || gitdir is null || HasDotAfterName(gitdir))
                return null;
            if (!Path.IsPathRooted(gitdir))
                gitdir = Path.Combine(Paths.GetParent(gitFile), gitdir);
            var written = Path.GetFullPath(gitdir).TrimEnd('/');
            var entry = Native.RealPath(gitdir);
            if (entry is null || written.Length == 0)
                return null;
            string? link = null;
            if (entry != written && !IsOneLinkOutside(written, entry, projectDir))
                return null;
            if (entry != written)
                link = written;
            var worktrees = Path.GetDirectoryName(entry);
            if (worktrees is null || Path.GetFileName(worktrees) != "worktrees")
                return null;
            var common = Path.GetDirectoryName(worktrees);
            if (common is null || common == "/")
                return null;
            if (ReadPathFile(Path.Combine(entry, "commondir"), "") != "../..")
                return null;
            return PointsBackTo(entry, gitFile) ? new(gitFile, entry, common, link, content) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="link"/>, a full path with no "." or "..", is a symlink in a real directory outside
    /// <paramref name="projectDir"/> that doesn't hold it either, whose target, as written, is
    /// <paramref name="entry"/>.
    /// </summary>
    private static bool IsOneLinkOutside(string link, string entry, string projectDir)
    {
        var linkDir = Path.GetDirectoryName(link);
        if (linkDir is null || linkDir == "/" || Native.RealPath(linkDir) != linkDir)
            return false;
        if (PathChecks.IsInside(projectDir, linkDir) || PathChecks.IsInside(linkDir, projectDir))
            return false;
        if (!PathChecks.IsLink(link) || Native.ReadLink(link) is not { } bytes
            || StrictUtf8.DecodeOrNull(bytes) is not { Length: > 0 } target
            || HasDotAfterName(target))
        {
            return false;
        }
        var resolved = Path.GetFullPath(Path.IsPathRooted(target) ? target : Path.Combine(linkDir, target));
        return resolved.TrimEnd('/') == entry;
    }

    /// <summary>
    /// Whether a path as written has a "." or ".." after another name, or any in an absolute path. Such a path is
    /// compared with its real path as text, which can pass while it goes through a symlink and back up: one the agent
    /// could repoint later. A relative path's leading ".." names only parents of a real directory.
    /// </summary>
    private static bool HasDotAfterName(string path)
    {
        var named = Path.IsPathRooted(path);
        foreach (var name in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (name is "." or "..")
            {
                if (named)
                    return true;
            }
            else
            {
                named = true;
            }
        }
        return false;
    }

    /// <summary>Whether the worktree entry's gitdir file names <paramref name="gitFile"/>.</summary>
    private static bool PointsBackTo(string entry, string gitFile)
    {
        var back = ReadPathFile(Path.Combine(entry, "gitdir"), "");
        if (back is null)
            return false;
        if (!Path.IsPathRooted(back))
            back = Path.Combine(entry, back);
        var backReal = Native.RealPath(back);
        return backReal is not null && backReal == Native.RealPath(gitFile);
    }

    /// <summary>
    /// Whether the worktree whose entry is <paramref name="entry"/> (a &lt;git dir&gt;/worktrees/&lt;name&gt;) is
    /// inside <paramref name="dir"/>, by the path its gitdir file names.
    /// </summary>
    /// <returns>False for an entry without a usable gitdir file: it counts as outside.</returns>
    /// <remarks>
    /// A path that exists is classified by its real path, resolved as written (a symlink before a ".." is followed
    /// first). Otherwise, unlike <see cref="PointsBackTo"/>, this takes "." and ".." as text, then resolves what
    /// exists of the path and keeps the rest, so a worktree that's gone is still classified by where it was.
    /// </remarks>
    internal static bool IsWorktreeInside(string dir, string entry)
    {
        try
        {
            var gitdir = ReadPathFile(Path.Combine(entry, "gitdir"), "");
            if (gitdir is null)
                return false;
            if (!Path.IsPathRooted(gitdir))
                gitdir = Path.Combine(entry, gitdir);
            var real = Native.RealPath(gitdir) ?? PathChecks.ResolveExisting(Path.GetFullPath(gitdir));
            return PathChecks.IsInside(dir, real);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the git dir a validated linked worktree's .git file names: &lt;common&gt;/worktrees/&lt;name&gt;.
    /// </summary>
    /// <returns>The entry's full path, or null if the file can't be read.</returns>
    internal static string? ReadWorktreeEntry(string gitFile)
    {
        try
        {
            return ReadGitFileTarget(gitFile, requireReal: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Finds the module repo whose checkout has <paramref name="gitFile"/> as its .git file.</summary>
    /// <param name="gitFile">A .git file in the project.</param>
    /// <param name="moduleRepos">The module repos whose checkouts are the project's own.</param>
    /// <returns>
    /// The module repo, or null unless it has the layout `git submodule` makes:
    /// <list type="bullet">
    /// <item>the file says "gitdir: &lt;repo&gt;", and that's where git resolves it (the real path of the value as
    /// written is that path, with no symlink in it), and &lt;repo&gt; is one of <paramref name="moduleRepos"/>;</item>
    /// <item>&lt;repo&gt;/config's core.worktree resolves back to the .git file's dir.</item>
    /// </list>
    /// </returns>
    /// <remarks>
    /// The repo's config and hooks are protected (and its list is the one taken at the session's start), so host git
    /// there runs nothing the sandbox wrote. This reads the files directly and never runs git.
    /// </remarks>
    internal static string? ResolveModuleCheckout(string gitFile, IReadOnlySet<string> moduleRepos)
    {
        try
        {
            if (moduleRepos.Count == 0 || PathChecks.IsLink(gitFile))
                return null;
            var repo = ReadGitFileTarget(gitFile, requireReal: true);
            if (repo is null || !moduleRepos.Contains(repo))
                return null;
            return HasWorktreeAt(repo, Paths.GetParent(gitFile)) ? repo : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the core.worktree in <paramref name="repo"/>'s own config leads to <paramref name="checkout"/>.
    /// </summary>
    /// <returns>Whether it does; false if the config can't be read or parsed.</returns>
    private static bool HasWorktreeAt(string repo, string checkout)
    {
        var config = Path.Combine(repo, "config");
        if (PathChecks.IsLink(config))
            return false;
        // An unreadable config: not a checkout Pen can vouch for.
        if (!GitConfigReader.TryParseFile(config, out var entries, out _, out _))
            return false;
        var worktree = GitConfigFile.FindLast(entries, "core", "worktree");
        if (string.IsNullOrEmpty(worktree))
            return false;
        if (!Path.IsPathRooted(worktree))
            worktree = Path.Combine(repo, worktree); // git resolves it from the git dir
        // git chdirs into the git dir and resolves the value physically, so ".." after a symlink leaves its target.
        var worktreeReal = Native.RealPath(worktree);
        return worktreeReal is not null && worktreeReal == Native.RealPath(checkout);
    }

    /// <summary>Finds the submodule repos git keeps in <paramref name="gitDir"/>.</summary>
    /// <returns>The module repos, parents before their nested repos and siblings in ordinal order.</returns>
    /// <remarks>
    /// <para>
    /// That's every git dir under modules/ (a submodule's name may contain "/", so they can sit at any depth) and
    /// under worktrees/*/modules/ (a linked worktree's own submodules), and recursively those of each one found
    /// (nested submodules). A git dir is a directory with HEAD plus objects and refs, or HEAD plus commondir
    /// (which callers refuse), as <see cref="IsGitDirLayout(string)"/> takes them.
    /// </para>
    /// <para>
    /// Any symlink met along the way is listed as is and not followed: git would follow it to a repo elsewhere, so
    /// callers refuse it too. A directory Pen quarantined (named …<see cref="GitQuarantine.Suffix"/>…) isn't walked,
    /// since repos nested in a quarantined one belong to no submodule. It reads directories only and never runs git.
    /// </para>
    /// </remarks>
    internal static IReadOnlyList<string> FindModuleRepos(string gitDir) => ScanModules(gitDir).Repos;

    /// <summary>Walks <paramref name="gitDir"/>'s submodule repos as <see cref="FindModuleRepos"/> does.</summary>
    /// <returns>
    /// The repos, with the directories it couldn't read (what's in those is unknown, so callers refuse or quarantine
    /// them) and every entry whose name isn't valid UTF-8, of any type.
    /// </returns>
    /// <remarks>
    /// Git keeps only directories with names it chose here, so callers refuse a bad name or report "couldn't check",
    /// because renaming the parent would take every submodule repo with it.
    /// </remarks>
    internal static ModuleScan ScanModules(string gitDir) => new ModuleWalk().Run(gitDir);

    /// <summary>
    /// Whether <paramref name="dir"/> has a git dir's layout, as git's is_git_directory takes it or more broadly.
    /// </summary>
    /// <remarks>
    /// Git wants a HEAD that's a symlink whose text starts with "refs/" (whatever it points to, a directory included)
    /// or a file reading as a ref or an object id. It then wants objects and refs that pass access(X_OK), which an
    /// executable file does too, or those of the commondir's target when there's a commondir. This takes the broader
    /// form: a HEAD that's a symlink or anything but a directory, with objects and refs of any type or a commondir of
    /// any type. Git skips the objects check when GIT_OBJECT_DIRECTORY is set, but Pen doesn't follow that, since
    /// logs/ would then count in every repo (it has HEAD and refs/).
    /// </remarks>
    private static bool IsGitDirLayout(string dir) =>
        IsGitDirLayout(
            head: IsHead(Path.Combine(dir, "HEAD")),
            objects: PathChecks.ExistsOrIsLink(Path.Combine(dir, "objects")),
            refs: PathChecks.ExistsOrIsLink(Path.Combine(dir, "refs")),
            commondir: PathChecks.ExistsOrIsLink(Path.Combine(dir, "commondir")));

    /// <summary>
    /// Whether a directory with <paramref name="entries"/> has a git dir's layout, by the names and types its listing
    /// reports, as <see cref="IsGitDirLayout(string)"/> takes it: a HEAD git could take for one, and objects and refs
    /// or a commondir, each of any type, with names compared ignoring case.
    /// </summary>
    internal static bool HasGitDirLayout(IEnumerable<ListedEntry> entries)
    {
        var head = false;
        var objects = false;
        var refs = false;
        var commondir = false;
        foreach (var entry in entries)
        {
            if (IsNamed(entry.Name, "HEAD"))
                head |= IsHead(entry.IsDirectory, entry.IsLink);
            else if (IsNamed(entry.Name, "objects"))
                objects = true;
            else if (IsNamed(entry.Name, "refs"))
                refs = true;
            else if (IsNamed(entry.Name, "commondir"))
                commondir = true;
        }
        return IsGitDirLayout(head, objects, refs, commondir);
    }

    /// <summary>
    /// Whether a git dir's layout is there, given which of its entries are: a HEAD git could take for one
    /// (<see cref="IsHead(bool, bool)"/>), and objects and refs or a commondir, each of any type.
    /// </summary>
    private static bool IsGitDirLayout(bool head, bool objects, bool refs, bool commondir) =>
        head && ((objects && refs) || commondir);

    /// <summary>Whether <paramref name="path"/> is a HEAD git could take for one: a symlink, or no directory.</summary>
    private static bool IsHead(string path) => PathChecks.IsLink(path) || File.Exists(path);

    /// <summary>
    /// Whether a listed HEAD is one git could take for one: a symlink (to a directory too), or anything but a
    /// directory.
    /// </summary>
    private static bool IsHead(bool isDir, bool isLink) => isLink || !isDir;

    /// <summary>
    /// Reads the path a .git file's "gitdir: " line names, as a full path; a relative path in it is from the file's
    /// own dir. With <paramref name="requireReal"/>, the value as written must resolve, as git resolves it, to the
    /// path it reads as.
    /// </summary>
    /// <returns>
    /// The full path, without a trailing slash, or null if the file doesn't name one, or if
    /// <paramref name="requireReal"/> and the value's real path isn't that path (nothing there, or a symlink in the
    /// way that leads elsewhere, such as "l/../x" with l a symlink).
    /// </returns>
    /// <remarks>
    /// Without <paramref name="requireReal"/>, the path is the value with "." and ".." taken as text, which is where
    /// git goes only when no symlink comes before a "..".
    /// </remarks>
    private static string? ReadGitFileTarget(string gitFile, bool requireReal)
    {
        var gitdir = ReadPathFile(gitFile, "gitdir: ");
        if (gitdir is null)
            return null;
        if (!Path.IsPathRooted(gitdir))
            gitdir = Path.Combine(Paths.GetParent(gitFile), gitdir);
        var full = Path.GetFullPath(gitdir).TrimEnd('/');
        if (!requireReal)
            return full;

        // Git opens the value as written and takes its real path, following any symlink before a later "..", so
        // resolve that, not the text form.
        return Native.RealPath(gitdir) == full ? full : null;
    }

    /// <summary>Reads a one-line file's value after <paramref name="prefix"/>.</summary>
    /// <returns>
    /// The value, or null if the file doesn't have that shape, starts with a byte order mark, isn't valid UTF-8, or
    /// isn't a regular file (a symlink isn't followed) of a reasonable size.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The read itself (<see cref="ReadPathText"/>) doesn't follow a symlink, so one swapped in after the check isn't
    /// read through. The symlink check stays because O_NOFOLLOW's value isn't known on every architecture.
    /// </para>
    /// <para>
    /// Git never writes a byte order mark here, and reads one as part of the file: a gitdir or commondir file's path
    /// then starts with U+FEFF, so it's relative to the file's dir, through a name only the sandbox would have made
    /// ("\uFEFF../.." is the file's dir itself once a directory named "\uFEFF.." is there). Rather than classify a
    /// worktree by that path (<see cref="IsWorktreeInside"/>), the file is refused.
    /// </para>
    /// </remarks>
    internal static string? ReadPathFile(string path, string prefix)
    {
        if (!File.Exists(path) || PathChecks.IsLink(path))
            return null;
        var text = ReadPathText(path);
        if (text is null || text.StartsWith('\uFEFF') || !text.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        var value = text[prefix.Length..].TrimEnd('\n', '\r');
        return value.Length == 0 || value.Contains('\n') || value.Contains('\0') ? null : value;
    }

    /// <summary>Reads a path file's text, never through a symlink at <paramref name="path"/>.</summary>
    /// <returns>The text, or null if it isn't valid UTF-8, or isn't a regular file of a reasonable size.</returns>
    /// <remarks>
    /// Git reads these files as bytes, so the text is exactly those bytes as UTF-8: a byte order mark stays, as
    /// U+FEFF, rather than being skipped or picking another encoding, so a value git reads differently doesn't match
    /// the one Pen expects. Bytes that aren't valid UTF-8 would decode to U+FFFD, naming a different path from the
    /// one git reads, so the file is unreadable instead.
    /// </remarks>
    internal static string? ReadPathText(string path)
    {
        if (Native.ReadProtected(path) is not { } file)
            return null;
        return StrictUtf8.DecodeOrNull(file.Bytes);
    }

    /// <summary>One walk of a project's tree, or of its git dir, collecting what it finds.</summary>
    /// <remarks>
    /// <para>
    /// The root is the project dir or the git dir; <paramref name="commonGitDir"/> is the project's common git dir,
    /// the root itself in a walk of the git dir, and <paramref name="worktreesOf"/> the git dir whose worktrees are the
    /// project's own, or null where none are. <paramref name="links"/> decides whether a symlink in the tree leads
    /// into the git dir; it's null in a walk of the git dir or of a tree with no git dir, where symlinks aren't looked
    /// at. Names compare case-insensitively, because on the Mac's file system .GIT is .git.
    /// </para>
    /// <para>
    /// A directory that can be entered but not listed (chmod 311) is noted, since host git could run in a repo in it.
    /// One that can't be entered at all (a root-owned 700 database directory) isn't, since host git can't get in
    /// either, unless it's this user's own and the walk may change modes: the user could open it with chmod, so it's
    /// opened, or noted if it can't be. The access(2) call and the read of a directory's raw names happen only after a
    /// listing fails or shows a name with U+FFFD in it, so a healthy tree pays nothing for them. A plain file with an
    /// undecodable name can't hold a repo, so it's left alone.
    /// </para>
    /// <para>
    /// A symlink is never followed. In the tree, one that leads to a directory at or inside the git dir, or would once
    /// a directory it names is made, is noted whatever its name, a .git symlink included, since git run through it
    /// starts in the git dir (<see cref="GitDirLinkCheck"/>). One Pen can't trace is noted separately, since it may
    /// lead there. This is defence in depth: the walk of the git dir finds a repo in the git dir itself, and this
    /// catches one put there after that walk (by a commit that makes objects/ab, say) or that the walk couldn't see.
    /// A symlink committed on a branch arrives only at checkout, so only the walk of the git dir covers that case. A
    /// symlink in the git dir isn't looked at, since what it leads to there is walked anyway, and what it leads to in
    /// the tree is the tree walk's concern.
    /// </para>
    /// <para>
    /// A .git directory isn't entered, since its contents are that repo's: it's noted, and the end check walks it once
    /// it's moved aside.
    /// </para>
    /// <para>
    /// In a walk of the git dir (<see cref="ScanGitDir"/>), the root's own .git counts and the git dir's own git dirs
    /// aren't repos. Nothing is skipped, by place or by name, since git can be started anywhere in the git dir through
    /// a symlink that arrives later or one that leads nowhere until a commit makes the directory it names. That
    /// includes the object stores and what Pen put aside (named …<see cref="GitQuarantine.Suffix"/>…), whose layout
    /// was broken when it was moved, so only a repo still inside one is noted.
    /// </para>
    /// </remarks>
    private sealed class NestedWalk(
        string root,
        string commonGitDir,
        string? worktreesOf,
        IReadOnlySet<string> moduleRepos,
        Func<string, bool>? tryMakeListable,
        GitDirLinkCheck? links)
    {
        private readonly List<NestedRepo> _repos = [];
        private readonly List<string> _unlistable = [];
        private readonly List<BadName> _badNames = [];
        private readonly List<string> _gitDirLinks = [];
        private readonly List<string> _untracedLinks = [];
        private readonly Stack<string> _pending = new();

        /// <summary>Whether this is a walk of the git dir: the root is the common git dir.</summary>
        private readonly bool _insideGitDir = root == commonGitDir;

        /// <summary>Walks from each of <paramref name="starts"/>: the root, or directories below it.</summary>
        /// <returns>What it found, each list in ordinal order.</returns>
        public NestedScan Run(IEnumerable<string> starts)
        {
            foreach (var start in starts)
            {
                _pending.Push(start);
                while (_pending.TryPop(out var dir))
                    ScanDirectory(dir);
            }
            return Result();
        }

        private NestedScan Result()
        {
            var repos = _repos.DistinctBy(r => r.Path, StringComparer.Ordinal).ToList();
            repos.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            var unlistable = _unlistable.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var badNames = _badNames.DistinctBy(n => n.DisplayPath, StringComparer.Ordinal).ToList();
            badNames.Sort((a, b) => string.CompareOrdinal(a.DisplayPath, b.DisplayPath));
            _gitDirLinks.Sort(StringComparer.Ordinal);
            _untracedLinks.Sort(StringComparer.Ordinal);
            return new(repos, unlistable, badNames, [.. _gitDirLinks], [.. _untracedLinks]);
        }

        /// <summary>Notes the repos in one directory and queues its subdirectories.</summary>
        private void ScanDirectory(string dir)
        {
            var entries = ListOrMakeListable(dir);
            if (entries is null)
                return;
            var undecodable = FindUndecodable(dir, entries);
            if (undecodable is null)
                return;
            if (ScanEntries(dir, entries, undecodable) && !(_insideGitDir && IsOwnGitDir(dir)))
            {
                // The HEAD that counts, git's own spelling first: renaming it breaks the layout.
                var head = entries.Where(e => IsNamed(e.Name, "HEAD") && IsHead(e.IsDirectory, e.IsLink))
                    .OrderBy(e => e.Name != "HEAD").First().Name;
                AddRepo(dir, Path.Combine(dir, head), NestedKind.Bare);
            }
        }

        /// <summary>Notes the repo in <paramref name="dir"/> that <paramref name="path"/> makes.</summary>
        private void AddRepo(string dir, string path, NestedKind kind) =>
            _repos.Add(new(path, kind, _insideGitDir ? FindRegion(dir) : GitDirRegion.Elsewhere));

        /// <summary>Where <paramref name="dir"/>, in the git dir, is, for the advice about a repo there.</summary>
        private GitDirRegion FindRegion(string dir)
        {
            var chain = Paths.EnumerateAncestors(dir).Prepend(dir);
            foreach (var at in chain.TakeWhile(at => at != root && PathChecks.IsInside(root, at)))
            {
                var parent = Path.GetDirectoryName(at);
                if (parent is not null && Path.GetFileName(at) is "refs" or "logs" && IsOwnGitDir(parent))
                    return GitDirRegion.Refs;
            }
            var worktrees = Path.GetDirectoryName(dir);
            if (worktrees is not null && Path.GetFileName(worktrees) == "worktrees"
                && Path.GetDirectoryName(worktrees) is { } owner && IsOwnRepo(owner))
            {
                return GitDirRegion.WorktreeEntry;
            }
            return GitDirRegion.Elsewhere;
        }

        /// <summary>
        /// Whether <paramref name="dir"/>, in the git dir, is one of its own git dirs: the git dir itself, a module
        /// repo kept in it, or a worktree entry of either whose commondir leads back to it, so git started there
        /// reads the config and hooks of one of those.
        /// </summary>
        /// <remarks>
        /// The commondir is resolved as git resolves it: a relative value from the entry, then the real path of that
        /// as written, so ".." after a symlink leaves the symlink's target. <c>git worktree add</c> writes "../..";
        /// libgit2 writes the common dir's full path, with a trailing slash. A file git would read differently (a
        /// symlink, a byte order mark, bytes that aren't UTF-8) leads nowhere Pen can vouch for.
        /// </remarks>
        private bool IsOwnGitDir(string dir)
        {
            if (IsOwnRepo(dir))
                return true;
            var worktrees = Path.GetDirectoryName(dir);
            if (worktrees is null || Path.GetFileName(worktrees) != "worktrees")
                return false;
            var owner = Path.GetDirectoryName(worktrees);
            if (owner is null || !IsOwnRepo(owner))
                return false;
            var common = ReadPathFile(Path.Combine(dir, "commondir"), "");
            if (common is null)
                return false;
            var real = Native.RealPath(Path.IsPathRooted(common) ? common : Path.Combine(dir, common));
            return real is not null && real == Native.RealPath(owner);
        }

        /// <summary>Whether <paramref name="dir"/> is the git dir or a module repo kept in it.</summary>
        private bool IsOwnRepo(string dir) => dir == root || moduleRepos.Contains(dir);

        /// <summary>
        /// Notes <paramref name="link"/>, a symlink in the tree, if it leads into the git dir, or would once a
        /// directory it names is made, or if Pen can't tell where it leads, whatever its name, and returns whether it
        /// was.
        /// </summary>
        private bool NoteLink(string link)
        {
            switch (links?.Trace(link))
            {
                case GitDirLinkCheck.Lead.Inside:
                    _gitDirLinks.Add(link);
                    return true;
                case GitDirLinkCheck.Lead.Unknown:
                    _untracedLinks.Add(link);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// Lists <paramref name="dir"/>, trying once to make it listable if it can be entered but not listed.
        /// </summary>
        /// <returns>
        /// The entries, or null if there's nothing to scan: the directory is gone, shut or noted unlistable.
        /// </returns>
        private IReadOnlyList<ListedEntry>? ListOrMakeListable(string dir)
        {
            var entries = DirectoryListing.ReadOrNull(dir);
            if (entries is not null)
                return entries;
            if (Native.IsShutOrGone(dir))
            {
                // Gone, or shut: nothing host git could reach until the user opens it, as easily as the sandbox shut
                // it. A walk that may change modes opens what this user could, as the watcher does: the directory it
                // listed this one in without search permission (mode 400), and this one if it's this user's. One it
                // can't open is noted unlistable.
                if (tryMakeListable is null)
                    return null;
                var parent = Paths.GetParent(dir);
                if (dir != root && !Native.CanEnter(parent) && tryMakeListable(parent))
                    entries = DirectoryListing.ReadOrNull(dir);
                if (entries is null && Native.IsShutOrGone(dir) && !IsOwnDirectory(dir))
                    return null;
            }
            if (entries is null && tryMakeListable is not null && tryMakeListable(dir))
                entries = DirectoryListing.ReadOrNull(dir);
            if (entries is null)
                _unlistable.Add(dir);
            return entries;
        }

        /// <summary>Whether <paramref name="dir"/> is a directory, not a symlink, that this user owns.</summary>
        private static bool IsOwnDirectory(string dir) =>
            Native.Stat(dir, follow: false) is { IsDirectory: true, IsSymlink: false, Owner: { } owner }
            && owner == Native.GetUid();

        /// <summary>
        /// Notes the entries of <paramref name="dir"/> whose names aren't valid UTF-8 and could hold a repo.
        /// </summary>
        /// <returns>
        /// The names of all its undecodable entries as listed, or null, noting the directory unlistable, if its raw
        /// names can't be read.
        /// </returns>
        private HashSet<string>? FindUndecodable(string dir, IReadOnlyList<ListedEntry> entries)
        {
            HashSet<string> undecodable = [];
            if (!entries.Any(e => HasReplacement(e.Name)))
                return undecodable;
            var raw = Native.ListUndecodable(dir);
            if (raw is null)
            {
                _unlistable.Add(dir);
                return null;
            }
            foreach (var entry in raw)
            {
                undecodable.Add(entry.DecodedName);
                if (entry.CouldHoldRepo)
                    _badNames.Add(BadName.FromEntry(dir, entry));
            }
            return undecodable;
        }

        /// <summary>
        /// Notes each .git in <paramref name="dir"/> and, in the tree, each symlink into the git dir, and queues its
        /// subdirectories.
        /// </summary>
        /// <returns>
        /// Whether <paramref name="dir"/> itself has a git dir's layout (<see cref="IsGitDirLayout(string)"/>).
        /// </returns>
        private bool ScanEntries(string dir, IReadOnlyList<ListedEntry> entries, HashSet<string> undecodable)
        {
            var head = false;
            var objects = false;
            var refs = false;
            var commondir = false;
            foreach (var entry in entries)
            {
                var path = Path.Combine(dir, entry.Name);
                // Unless a real entry has the name it decodes to, which is scanned as usual.
                if (undecodable.Contains(entry.Name) && !Path.Exists(path))
                    continue;
                // Every spelling Git refuses to check out as .git, as the proxy's watcher matches them.
                if (DotGit.IsDotGit(entry.Name))
                {
                    NoteGitEntry(dir, entry, path);
                    continue; // a .git's contents belong to that repo
                }
                // Of any type, as IsGitDirLayout says.
                if (IsNamed(entry.Name, "HEAD"))
                    head |= IsHead(entry.IsDirectory, entry.IsLink);
                else if (IsNamed(entry.Name, "objects"))
                    objects = true;
                else if (IsNamed(entry.Name, "refs"))
                    refs = true;
                else if (IsNamed(entry.Name, "commondir"))
                    commondir = true;

                if (entry.IsLink)
                    NoteLink(path);
                else if (entry.IsDirectory)
                    _pending.Push(path);
            }
            return IsGitDirLayout(head, objects, refs, commondir);
        }

        /// <summary>
        /// Notes the .git at <paramref name="path"/> unless it's the project's own, a worktree of it or a known
        /// submodule's checkout. In the tree, a .git symlink that leads into the git dir is noted as such a symlink.
        /// </summary>
        private void NoteGitEntry(string dir, ListedEntry entry, string path)
        {
            if (dir == root && !_insideGitDir && IsNamed(entry.Name, ".git"))
                return; // the project's own; never descended into
            if (entry.IsLink)
            {
                if (!NoteLink(path))
                    AddRepo(dir, path, NestedKind.GitLink);
            }
            else if (entry.IsDirectory)
            {
                AddRepo(dir, path, NestedKind.GitDir);
            }
            else if ((worktreesOf is null || ResolveWorktree(path) != worktreesOf)
                && ResolveModuleCheckout(path, moduleRepos) is null)
            {
                AddRepo(dir, path, NestedKind.GitFile);
            }
        }
    }

    /// <summary>One walk of a git dir's submodule repos, collecting what it finds.</summary>
    private sealed class ModuleWalk
    {
        private readonly List<string> _repos = [];
        private readonly List<string> _unreadable = [];
        private readonly List<BadName> _badNames = [];

        /// <summary>Walks the submodule repos in <paramref name="gitDir"/>, recursively.</summary>
        public ModuleScan Run(string gitDir)
        {
            AddModuleRepos(gitDir);
            return new([.. _repos], [.. _unreadable], [.. _badNames]);
        }

        /// <summary>
        /// Adds the module repos in <paramref name="gitDir"/>'s modules/ and its worktrees' modules/.
        /// </summary>
        private void AddModuleRepos(string gitDir)
        {
            WalkModules(Path.Combine(gitDir, "modules"));
            var worktrees = Path.Combine(gitDir, "worktrees");
            if (PathChecks.IsLink(worktrees) || !Directory.Exists(worktrees))
                return; // a symlinked worktrees/ is refused by the mounts
            var entries = ListOrNote(worktrees);
            if (entries is null)
                return;
            var undecodable = NoteBadNames(worktrees, entries);
            if (undecodable is null)
                return;
            foreach (var worktree in entries)
            {
                if (!undecodable.Contains(Path.GetFileName(worktree)) && !PathChecks.IsLink(worktree))
                    WalkModules(Path.Combine(worktree, "modules"));
            }
        }

        /// <summary>
        /// Adds the module repos at or below <paramref name="dir"/>, a modules/ dir or a level in one.
        /// </summary>
        private void WalkModules(string dir)
        {
            if (PathChecks.IsLink(dir))
            {
                _repos.Add(dir);
                return;
            }
            if (!Directory.Exists(dir))
                return;
            var entries = ListOrNote(dir);
            if (entries is null)
                return;
            var undecodable = NoteBadNames(dir, entries);
            if (undecodable is null)
                return;
            foreach (var entry in entries)
            {
                // Unless a real entry has the name it decodes to, which is walked as usual.
                if (undecodable.Contains(Path.GetFileName(entry)) && !Path.Exists(entry))
                    continue;
                if (!WalkModuleEntry(dir, entry))
                    return;
            }
        }

        /// <summary>Adds the module repos at or below one entry of a modules/ level.</summary>
        /// <returns>False if <paramref name="dir"/> turned out unreadable, which ends its walk.</returns>
        private bool WalkModuleEntry(string dir, string entry)
        {
            // Before the symlink test, so a quarantined symlink isn't flagged and renamed again.
            if (Path.GetFileName(entry).Contains(GitQuarantine.Suffix, StringComparison.Ordinal))
                return true;
            if (PathChecks.IsLink(entry))
            {
                _repos.Add(entry);
            }
            else if (!Path.Exists(entry))
            {
                // Listed but not there to stat: dir can be read but not entered.
                _unreadable.Add(dir);
                return false;
            }
            else if (!Directory.Exists(entry))
            {
                return true; // git keeps only directories here
            }
            else if (IsGitDirLayout(entry))
            {
                _repos.Add(entry);
                AddModuleRepos(entry);
            }
            else
            {
                WalkModules(entry); // a level of a name with "/" in it
            }
            return true;
        }

        /// <summary>Notes the entries of <paramref name="dir"/> whose names aren't valid UTF-8.</summary>
        /// <returns>
        /// Their names as listed, or null, noting the directory unreadable, if its raw names can't be read.
        /// </returns>
        private HashSet<string>? NoteBadNames(string dir, List<string> entries)
        {
            if (!entries.Any(e => HasReplacement(Path.GetFileName(e))))
                return [];
            var raw = Native.ListUndecodable(dir);
            if (raw is null)
            {
                _unreadable.Add(dir);
                return null;
            }
            _badNames.AddRange(raw.Select(entry => BadName.FromEntry(dir, entry)));
            return raw.Select(entry => entry.DecodedName).ToHashSet(StringComparer.Ordinal);
        }

        /// <summary>Lists <paramref name="dir"/>'s entries in ordinal order.</summary>
        /// <returns>The entries; none if it's gone; null, noting it unreadable, if it can't be read.</returns>
        private List<string>? ListOrNote(string dir)
        {
            try
            {
                return [.. Directory.EnumerateFileSystemEntries(dir).Order(StringComparer.Ordinal)];
            }
            catch (DirectoryNotFoundException)
            {
                return [];
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _unreadable.Add(dir);
                return null;
            }
        }
    }
}

/// <summary>A linked worktree as <see cref="RepoScan.ResolveLinkedWorktree"/> validated it.</summary>
/// <param name="GitFile">Its .git file.</param>
/// <param name="Entry">Its entry, &lt;common&gt;/worktrees/&lt;name&gt;, by its real path.</param>
/// <param name="CommonDir">Its common git dir, the main checkout's .git (or a bare repo).</param>
/// <param name="Link">The symlink outside the project its .git file's gitdir goes through, or null for none.</param>
/// <param name="Content">The .git file's content, exactly.</param>
internal sealed record LinkedWorktree(string GitFile, string Entry, string CommonDir, string? Link, string Content)
{
    /// <summary>Gets the worktree's directory.</summary>
    public string Dir => Paths.GetParent(GitFile);

    /// <summary>Gets the entry's name in its common dir's worktrees/.</summary>
    public string EntryName => System.IO.Path.GetFileName(Entry);
}

/// <summary>What the walk of a project's tree, or of its git dir, found.</summary>
/// <param name="Repos">The repos below the root, in ordinal order of their paths.</param>
/// <param name="UnlistableDirs">The directories it could enter but not list (chmod 311), in ordinal order.</param>
/// <param name="BadNames">The entries it couldn't name that could hold a repo, in ordinal order.</param>
/// <param name="GitDirLinks">
/// The symlinks in the tree that lead into the common git dir, or would once a directory they name is made, in
/// ordinal order; none in a walk of the git dir.
/// </param>
/// <param name="UntracedLinks">
/// The symlinks in the tree that Pen can't tell lead elsewhere (<see cref="GitDirLinkCheck.Lead.Unknown"/>), in
/// ordinal order; none in a walk of the git dir.
/// </param>
internal sealed record NestedScan(
    IReadOnlyList<NestedRepo> Repos,
    IReadOnlyList<string> UnlistableDirs,
    IReadOnlyList<BadName> BadNames,
    IReadOnlyList<string> GitDirLinks,
    IReadOnlyList<string> UntracedLinks);

/// <summary>
/// A repo below the root of a walk (the project dir, or its git dir), by the entry that makes it one: the .git, or a
/// bare repo's HEAD. Region is where in the git dir it is, for the advice, and Elsewhere for one in the tree.
/// </summary>
internal sealed record NestedRepo(string Path, NestedKind Kind, GitDirRegion Region = GitDirRegion.Elsewhere)
{
    public string RepoDir => Paths.GetParent(Path);
}

/// <summary>What makes a directory below the project root a repo.</summary>
internal enum NestedKind
{
    /// <summary>A .git directory: a repo with its own config and hooks.</summary>
    GitDir,
    /// <summary>A .git file (gitfile) that isn't one of the project's own worktrees or submodule checkouts.</summary>
    GitFile,
    /// <summary>A .git symlink.</summary>
    GitLink,
    /// <summary>
    /// A directory git takes for a bare repo: HEAD plus objects and refs, or HEAD plus commondir (as
    /// <see cref="RepoScan"/>'s IsGitDirLayout takes them).
    /// </summary>
    Bare,
}

/// <summary>Where in the git dir a repo the walk of it found is, for the advice about it.</summary>
internal enum GitDirRegion
{
    /// <summary>Nowhere in particular.</summary>
    Elsewhere,
    /// <summary>
    /// In refs/ or logs/ of the git dir or one of its own: ref names (a branch named HEAD beside ones under objects/
    /// and refs/, say) lay it out as a git dir.
    /// </summary>
    Refs,
    /// <summary>
    /// In an entry of the git dir's or a module repo's worktrees/: as a repo, one whose commondir doesn't lead back.
    /// </summary>
    WorktreeEntry,
}

/// <summary>What the walk of a git dir's submodule repos found.</summary>
/// <param name="Repos">The module repos, parents before their nested repos.</param>
/// <param name="UnreadableDirs">The directories it couldn't read, so what's in them is unknown.</param>
/// <param name="BadNames">The entries whose names aren't valid UTF-8, of any type.</param>
internal sealed record ModuleScan(
    IReadOnlyList<string> Repos,
    IReadOnlyList<string> UnreadableDirs,
    IReadOnlyList<BadName> BadNames);

/// <summary>An entry a scan can't look inside, since its name isn't valid UTF-8.</summary>
/// <param name="DisplayPath">
/// The entry's path for messages, with its name exact (<see cref="UndecodableEntry.EscapedName"/>).
/// </param>
/// <param name="EndsInNewline">Whether its name ends in a newline, so no command Pen could print would name it.</param>
/// <remarks>
/// .NET's listing has U+FFFD in place of the bad bytes, so that string names nothing (or another entry), while git
/// on this machine can still enter it.
/// </remarks>
internal sealed record BadName(string DisplayPath, bool EndsInNewline)
{
    /// <summary>Creates the bad name for <paramref name="entry"/>, listed in <paramref name="dir"/>.</summary>
    public static BadName FromEntry(string dir, UndecodableEntry entry) =>
        new(Path.Combine(dir, entry.EscapedName), entry.EndsInNewline);
}
