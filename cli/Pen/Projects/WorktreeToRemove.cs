using Pen.GitProtection;
using Pen.Platform;
using Pen.Shared.Text;

namespace Pen.Projects;

/// <summary>The linked worktree pen worktree remove is to remove, found and checked.</summary>
/// <param name="Dir">
/// Its real path; for one that's gone, its parent's real path and its name. Git deletes this tree, and Pen what Git
/// leaves of it, so it's never anything but a validated worktree of the repo.
/// </param>
/// <param name="Entry">Its entry, &lt;common git dir&gt;/worktrees/&lt;name&gt;, a real directory.</param>
/// <param name="IsGone">Whether nothing is at <paramref name="Dir"/>, so Git only deletes the (prunable) entry.</param>
/// <remarks>
/// It reads files and never runs Git. Agents can write the entries of worktrees made after their sessions started,
/// so the checks are made again once those sessions are paused, and they only ever refuse more for what an agent
/// wrote.
/// </remarks>
internal sealed record WorktreeToRemove(string Dir, string Entry, bool IsGone)
{
    /// <summary>Resolves <paramref name="given"/> and checks it's a linked worktree of the project's repo.</summary>
    /// <param name="given">The path as given, absolute or relative to <paramref name="startDir"/>.</param>
    /// <param name="startDir">The directory Pen started in.</param>
    /// <param name="host">The host, for <see cref="Project.CheckAllowed"/>.</param>
    /// <param name="project">The project Pen started in: a repo with a main checkout.</param>
    /// <returns>The worktree, or the entry of one that's gone (Git's prunable worktree).</returns>
    /// <exception cref="PenException">It's refused; the message says why.</exception>
    /// <remarks>
    /// The parent is resolved and the last component isn't: a symlink there is refused rather than followed, so the
    /// path named is the one deleted. The real path is taken after that, which on macOS also gives the case on disk
    /// and the Unicode form of each name as stored, which must be form C there (<see cref="RequireFormC"/>).
    /// </remarks>
    public static WorktreeToRemove Find(string given, string startDir, HostEnv host, Project project)
    {
        var common = project.CommonGitDir
            ?? throw new ArgumentException("the project isn't a repo", nameof(project));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(given, startDir));
        var name = Path.GetFileName(full);
        if (full == "/" || name.Length == 0)
            throw Refuse(given, "it names no directory");
        var parent = Paths.GetParent(full);
        var realParent = Native.RealPath(parent)
            ?? throw Refuse(given, $"its parent {Out.Field(parent)} can't be resolved");
        var path = Path.Combine(realParent, name);
        // Pen passes Git the path as text, encoded as UTF-8: bytes that aren't would reach Git as another name.
        if (path.Contains('\uFFFD'))
            throw Refuse(path, "its path isn't valid UTF-8 (or holds U+FFFD), so pen can't name it to Git exactly");
        var status = Native.Stat(path, follow: false, out var missing);
        if (status is null)
        {
            if (!missing)
                throw Refuse(path, "pen can't look it up");
            RequireFormC(path);
            return FindGone(path, common);
        }
        if (status is { IsSymlink: true })
        {
            var target = Native.RealPath(path) is { } real ? $" ({Out.Field(real)})" : "";
            throw Refuse(path, $"it's a symlink: name the worktree itself{target}");
        }
        if (status is not { IsDirectory: true })
            throw Refuse(path, "it isn't a directory");
        var dir = Native.RealPath(path) ?? throw Refuse(path, "pen can't resolve it");
        RequireFormC(dir);
        if (dir == project.RepoDir)
            throw Refuse(dir, "it's the repo's main checkout, which pen never removes");
        var gitFile = Path.Combine(dir, ".git");
        var worktreeCommon = RepoScan.ResolveWorktree(gitFile)
            ?? throw Refuse(dir, Directory.Exists(gitFile)
                ? "it's a main checkout, which pen never removes"
                : "it isn't a linked worktree: its .git file is missing or doesn't lead to a valid entry");
        if (worktreeCommon != common)
        {
            throw Refuse(dir, $"it's a worktree of another repo, whose git dir is {Out.Field(worktreeCommon)}: " +
                "run pen worktree remove from that repo");
        }
        var entry = RepoScan.ReadWorktreeEntry(gitFile);
        if (entry is null || !IsEntryOf(entry, common))
            throw Refuse(dir, $"its .git file doesn't name an entry directly in {Out.Field(Worktrees(common))}");
        RequireGitTakesOnly(dir, entry, common);
        try
        {
            Project.CheckAllowed(dir, host);
        }
        catch (PenException exception)
        {
            throw Refuse(dir, $"a session couldn't run there ({exception.Message})");
        }
        return new(dir, entry, IsGone: false);
    }

    /// <summary>
    /// Refuses a worktree with another checkout of the repo, or a directory a sandbox writes, inside it: Git would
    /// delete it (with --force, repos and all) while Pen holds only this worktree's lock, and a session could be
    /// running there.
    /// </summary>
    /// <param name="project">The project Pen started in.</param>
    /// <param name="trees">Every tree a sandbox writes (<see cref="SandboxTrees.Find"/>).</param>
    /// <exception cref="PenException">One is inside it, or Pen can't tell.</exception>
    /// <remarks>
    /// <para>
    /// They come from Pen's own records and the repo's entries, never from a listing of the worktree, where an agent
    /// can hide things: the main checkout; every other entry in .git/worktrees, by where its gitdir leads, resolved
    /// as far as it exists, so a worktree that's gone counts where it was (an agent can forge an entry made after its
    /// session started, which only refuses more, or delete one, which the records still catch if a session ran
    /// there); and every dir any runtime dir records (a session's project dir, main checkout or common git dir, and
    /// each project's main checkout), by its path as recorded and as it resolves now, with the state and cache roots.
    /// </para>
    /// <para>
    /// A recorded dir that's been moved inside since its last session isn't found, but no session can run there
    /// without its start recording it again. Paths are compared ignoring case, so one spelled otherwise on a
    /// case-insensitive volume still counts; on a case-sensitive one, that only refuses more.
    /// </para>
    /// </remarks>
    public void RequireNothingInside(Project project, SandboxTrees trees)
    {
        // Git deletes nothing there.
        if (IsGone)
            return;
        if (Holds(project.RepoDir))
            throw Refuse(Dir, $"the repo's main checkout {Out.Field(project.RepoDir)} is inside it");
        if (project.CommonGitDir is { } common
            && (Holds(common) || string.Equals(common, Dir, StringComparison.OrdinalIgnoreCase)))
        {
            throw Refuse(Dir, $"the repo's git dir {Out.Field(common)} is inside it, or is it");
        }
        var worktrees = Paths.GetParent(Entry);
        var entries = DirectoryListing.ReadOrNull(worktrees)
            ?? throw Refuse(Dir, $"pen can't list {Out.Field(worktrees)}, so it can't tell whether another " +
                "worktree of the repo is inside it");
        foreach (var listed in entries)
        {
            var other = Path.Combine(worktrees, listed.Name);
            if (other != Entry && RepoScan.IsWorktreeInside(Dir, other))
            {
                throw Refuse(Dir, $"the worktree whose entry is {Out.Field(other)} is inside it, or is said " +
                    "to be: remove that one first");
            }
        }
        if (!trees.IsComplete)
        {
            throw Refuse(Dir, "pen can't read " + string.Join(", ", trees.Unreadable.Select(Out.Field)) +
                ", so it can't tell whether a directory a sandbox writes is inside it");
        }
        foreach (var tree in trees.Dirs)
        {
            if (Holds(tree) || Holds(PathChecks.ResolveExisting(tree)))
                throw Refuse(Dir, $"{Out.Field(tree)}, where a sandbox writes, is inside it");
        }
    }

    /// <summary>
    /// Refuses a worktree inside a directory another repo's sandbox writes, or Pen's state or caches: Pen pauses only
    /// this repo's sessions, and another's could write in the tree while Git or Pen deletes it.
    /// </summary>
    /// <param name="others">The trees other repos' sandboxes write (<see cref="SandboxTrees.FindOthers"/>).</param>
    /// <exception cref="PenException">It's inside one, or Pen can't tell.</exception>
    /// <remarks>
    /// The worktree itself counts too: a session of another repo runs there if Pen ever took it for a project of its
    /// own (when its .git file was broken, say). Each dir is matched by identity, without following a symlink.
    /// </remarks>
    public void RequireOutsideOtherSandboxes(SandboxTrees others)
    {
        if (!others.IsComplete)
        {
            throw Refuse(Dir, "pen can't read " + string.Join(", ", others.Unreadable.Select(Out.Field)) +
                ", so it can't tell whether another repo's sandbox writes there");
        }
        if (others.ContainsWithoutFollowing(Dir))
        {
            throw Refuse(Dir, "it's inside a directory another repo's sandbox writes (or Pen's state or caches), " +
                "whose sessions pen can't pause while the worktree is deleted");
        }
    }

    /// <summary>Finds the entry of a worktree that's gone, as git worktree remove finds it by its path.</summary>
    /// <param name="path">The worktree's path: its parent's real path and its name.</param>
    /// <param name="common">The repo's common git dir.</param>
    /// <exception cref="PenException">
    /// No entry names it, or several might, or the one that does isn't as Git writes it, or the entries can't be read.
    /// </exception>
    private static WorktreeToRemove FindGone(string path, string common)
    {
        var taken = FindTakenBy(path, common);
        return taken switch
        {
            [var only] when only.WrittenFor == path => new(path, only.Entry, IsGone: true),
            [var only] => throw Refuse(path, $"it doesn't exist, and the gitdir in the entry {Out.Field(only.Entry)} " +
                $"that names it doesn't name {Out.Field(path + "/.git")} exactly, as Git writes it: once every " +
                "session in the repo has ended, run git worktree prune"),
            [] => throw Refuse(path, "it doesn't exist, and no worktree of this repo is registered there"),
            _ => throw Refuse(path, "it doesn't exist, and several of the repo's worktree entries name it: " +
                string.Join(", ", taken.Select(entry => Out.Field(entry.Entry)))),
        };
    }

    /// <summary>
    /// Refuses unless <c>git worktree remove</c>, given <paramref name="dir"/>, takes <paramref name="entry"/> and
    /// no other, and deletes <paramref name="dir"/> itself.
    /// </summary>
    /// <param name="dir">The worktree's real path, which Pen passes to Git.</param>
    /// <param name="entry">Its entry, as its .git file names it.</param>
    /// <param name="common">The repo's common git dir.</param>
    /// <remarks>
    /// Git deletes the path it has for the entry (wt->path), taken from the entry's gitdir as text, not where it
    /// leads: so the gitdir must be exactly what Git writes for this worktree, as a gitdir through a symlink or with a
    /// "." in it could lead elsewhere when Git deletes it, or have another entry taken (<see cref="FindTakenBy"/>).
    /// </remarks>
    private static void RequireGitTakesOnly(string dir, string entry, string common)
    {
        var taken = FindTakenBy(dir, common);
        if (!taken.Any(found => found.Entry == entry && found.WrittenFor == dir))
        {
            throw Refuse(dir, $"the gitdir in its entry {Out.Field(entry)} doesn't name {Out.Field(dir + "/.git")} " +
                "exactly, as Git writes it, so git worktree remove could take another entry or directory for it: " +
                "once every session in the repo has ended, run git worktree repair in it");
        }
        if (taken.FirstOrDefault(found => found.Entry != entry) is { } other)
            throw RefuseTakenToo(dir, other);
    }

    /// <summary>
    /// Finds the entries <c>git worktree remove</c> could take for <paramref name="path"/>: those whose path as Git
    /// has it is <paramref name="path"/> or ends with it after a "/", ignoring case.
    /// </summary>
    /// <exception cref="PenException">
    /// Git could take the main checkout for it, or an entry Pen can't read as Git does: one that isn't listed by its
    /// own name, or is a symlink, or whose gitdir isn't a regular file Pen can read, isn't valid UTF-8, or is relative
    /// and doesn't resolve (<see cref="ReadGitEntry"/>).
    /// </exception>
    /// <remarks>
    /// <para>
    /// Git's find_worktree (worktree.c) first tries find_worktree_by_suffix: if exactly one worktree's path, the main
    /// checkout's included, ends with the argument at a directory boundary (or is it), compared ignoring case when
    /// core.ignorecase is set, it takes that one and nothing is resolved. Only if none or several do does it compare
    /// real paths. So once the target's path is the argument itself and no other entry's matches, Git takes the
    /// target. Git folds case with strcasecmp, which in a UTF-8 locale on macOS folds bytes as Latin-1 too (0xC3 as
    /// 0xE3, so "é" matches bytes that aren't UTF-8): pen worktree remove runs Git with LC_ALL=C, where it folds ASCII
    /// letters only, and refuses every entry whose gitdir isn't valid UTF-8. Case is ignored here whatever
    /// core.ignorecase says, folding at least what Git then folds, which only refuses more. On macOS the Unicode
    /// forms of a name count as one too (<see cref="IsTakenFor"/>).
    /// </para>
    /// <para>
    /// An entry an agent forges this way (one made after its session started) only refuses more, and the check is
    /// made again with the sessions paused, so what Git reads then is what Pen read.
    /// </para>
    /// </remarks>
    private static List<GitEntry> FindTakenBy(string path, string common)
    {
        // Git's main worktree: the common dir's real path, without a "/.git" at its end.
        var main = Native.RealPath(common) ?? common;
        if (main.EndsWith("/.git", StringComparison.Ordinal))
            main = main[..^"/.git".Length];
        if (IsTakenFor(main, path))
            throw Refuse(path, "git worktree remove would take the repo's main checkout for it");
        var worktrees = Worktrees(common);
        var listing = Native.Stat(worktrees, follow: false) is { IsDirectory: true }
            ? DirectoryListing.ReadOrNull(worktrees)
            : null;
        var entries = listing ?? throw Refuse(path, $"pen can't list {Out.Field(worktrees)}, so it can't tell " +
            "which worktree entry git worktree remove would take for it");
        List<GitEntry> taken = [];
        foreach (var listed in entries)
        {
            var entry = Path.Combine(worktrees, listed.Name);
            if (listed.IsLink || listed.Name.Contains('\uFFFD'))
            {
                throw Refuse(path, $"{Out.Field(entry)} is a symlink, or isn't named in UTF-8, so pen can't read " +
                    "it as Git does: once every session in the repo has ended, remove it");
            }
            if (ReadGitEntry(entry, path) is { } read && read.Paths.Any(found => IsTakenFor(found, path)))
                taken.Add(read);
        }
        return taken;
    }

    /// <summary>
    /// Whether Git's find_worktree_by_suffix takes a worktree whose path is <paramref name="worktree"/> for the
    /// argument <paramref name="given"/>: it's that or ends with it after a "/", ignoring case.
    /// </summary>
    /// <remarks>
    /// On macOS the two are compared in normalization form C as well, so an NFC and an NFD spelling of the same
    /// text match: Git there converts its argument to form C unless core.precomposeunicode is off (Pen turns it off
    /// for its call, and only refuses more here), and the file system takes either spelling for the same name.
    /// </remarks>
    /// <exception cref="PenException">
    /// The forms couldn't be compared, so <paramref name="given"/> is refused.
    /// </exception>
    private static bool IsTakenFor(string worktree, string given) =>
        EndsWithPath(worktree, given) || EndsWithPath(ToFormC(worktree, given), ToFormC(given, given));

    /// <summary>
    /// Whether <paramref name="path"/> is <paramref name="end"/> or ends with it after a "/", ignoring case.
    /// </summary>
    private static bool EndsWithPath(string path, string end) =>
        path.EndsWith(end, StringComparison.OrdinalIgnoreCase)
            && (path.Length == end.Length || path[^(end.Length + 1)] == '/');

    /// <summary>
    /// Refuses <paramref name="path"/>, the one Pen passes to Git, unless it's in Unicode normalization form C on
    /// macOS.
    /// </summary>
    /// <remarks>
    /// With core.precomposeunicode on, Git on macOS converts its arguments to form C before it looks the worktree up,
    /// so a path in another form would reach the lookup as other text than Pen checked. Pen turns that off for its
    /// call; this makes sure the two agree even so. On Linux Git converts nothing, and nothing is refused.
    /// </remarks>
    private static void RequireFormC(string path)
    {
        if (ToFormC(path, path) != path)
        {
            throw Refuse(path, "its path isn't in Unicode normalization form C (a letter and its accent as one " +
                "character), so Git on macOS could take it for another path: rename what in it isn't");
        }
    }

    /// <summary>Gets <paramref name="text"/> in normalization form C on macOS, and as it is elsewhere.</summary>
    /// <exception cref="PenException">
    /// CoreFoundation couldn't make the string, so <paramref name="refused"/> is refused.
    /// </exception>
    private static string ToFormC(string text, string refused)
    {
        try
        {
            return Native.NormalizeFormC(text);
        }
        catch (OutOfMemoryException)
        {
            throw Refuse(refused, "CoreFoundation couldn't make a string, so pen can't compare paths' Unicode forms");
        }
    }

    /// <summary>Reads an entry as Git's get_linked_worktree (worktree.c) does.</summary>
    /// <param name="entry">The entry, &lt;common git dir&gt;/worktrees/&lt;name&gt;.</param>
    /// <param name="refused">The path to name if Pen refuses.</param>
    /// <returns>What Git takes from it, or null if Git passes over it (it has no gitdir, or an empty one).</returns>
    /// <exception cref="PenException">
    /// The gitdir isn't a regular file Pen can read, holds a NUL, isn't valid UTF-8, or is relative and doesn't
    /// resolve with realpath(3).
    /// </exception>
    /// <remarks>
    /// <para>
    /// Git reads the whole gitdir file, cuts off trailing spaces, tabs, newlines and carriage returns (its own
    /// isspace), then one "/.git" at the end, exactly as written. An absolute path is then taken as it is, never
    /// resolved or normalized; a relative one is joined to the entry ("worktrees/&lt;name&gt;/" and the text) and
    /// resolved with strbuf_realpath_forgiving, which keeps missing components and still follows the symlinks after
    /// them, dangling ones included. Pen resolves it with realpath(3), which gives the same path only when every
    /// component exists, so it refuses a relative gitdir that doesn't resolve that way.
    /// </para>
    /// <para>
    /// Git writes (write_worktree_linking_files) the worktree's real path and "/.git", or with
    /// worktree.useRelativePaths that path relative to the entry: "../" as many times as needed, then names.
    /// </para>
    /// </remarks>
    private static GitEntry? ReadGitEntry(string entry, string refused)
    {
        var file = Path.Combine(entry, "gitdir");
        RegularFile? read;
        try
        {
            read = Native.ReadProtected(file);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw Refuse(refused, $"pen can't read {Out.Field(file)} ({Out.Describe(exception)}), so it can't tell " +
                "which worktree Git takes that entry for");
        }
        if (read is null)
        {
            throw Refuse(refused, $"{Out.Field(file)} isn't a regular file of a reasonable size, so pen can't tell " +
                "which worktree Git takes that entry for: once every session in the repo has ended, remove the entry");
        }
        if (read.Bytes.Length == 0)
            return null;
        // Git takes the path as a C string, so up to the first NUL: an absolute gitdir with one would name a path Pen
        // doesn't see, and a relative one no path .NET can resolve.
        if (read.Bytes.AsSpan().Contains((byte)0))
        {
            throw Refuse(refused, $"{Out.Field(file)} holds a NUL byte, so pen can't tell which worktree Git takes " +
                "that entry for: once every session in the repo has ended, remove the entry");
        }
        ReadOnlySpan<byte> bytes = read.Bytes.AsSpan().TrimEnd(" \t\n\r"u8);
        // Git compares the bytes, folding case as the locale says: bytes that aren't UTF-8 are no text Pen can compare
        // as Git does, so any entry with them is refused, never decoded lossily.
        var text = StrictUtf8.DecodeOrNull(bytes) ?? throw Refuse(refused, $"{Out.Field(file)} isn't valid UTF-8, so " +
            "pen can't tell which worktree Git takes that entry for: once every session in the repo has ended, run " +
            "git worktree repair or prune");
        var namesGit = text.EndsWith("/.git", StringComparison.Ordinal);
        if (namesGit)
            text = text[..^"/.git".Length];
        if (text.StartsWith('/'))
            return new(entry, [text], namesGit ? text : null);

        var joined = entry + "/" + text;
        // realpath(3) and Git's strbuf_realpath_forgiving agree only when every component exists: past a missing one
        // Git still follows symlinks (a dangling one, or one reached through "missing/.."), which Pen doesn't emulate.
        var real = Native.RealPath(joined) ?? throw Refuse(refused, $"{Out.Field(file)} holds a relative path that " +
            "doesn't resolve (a directory in it is missing, or a symlink in it dangles), so pen can't tell which " +
            "worktree Git takes that entry for: once every session in the repo has ended, run git worktree repair " +
            "or prune");
        var lexical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(joined));
        var resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(real));
        var asWritten = namesGit && IsWrittenRelative(text) && lexical == resolved;
        return new(entry, [.. new[] { lexical, resolved }.Distinct(StringComparer.Ordinal)],
            asWritten ? lexical : null);
    }

    /// <summary>
    /// Whether a relative gitdir, without its "/.git", is as Git writes one: "../" repeated, then names.
    /// </summary>
    private static bool IsWrittenRelative(string text)
    {
        var parts = text.Split('/');
        var start = 0;
        while (start < parts.Length && parts[start] == "..")
            start++;
        return parts[start..].All(part => part is not ("" or "." or ".."));
    }

    private static PenException RefuseTakenToo(string path, GitEntry other) =>
        Refuse(path, $"git worktree remove could take the entry {Out.Field(other.Entry)} for it, as that one's " +
            $"gitdir names {Out.Field(other.Paths[0])}: once every session in the repo has ended, run git worktree " +
            "repair or prune");

    /// <summary>An entry in .git/worktrees, as <c>git worktree remove</c> takes it when it looks a path up.</summary>
    /// <param name="Entry">The entry, &lt;common git dir&gt;/worktrees/&lt;name&gt;.</param>
    /// <param name="Paths">
    /// The paths Git may have for it (wt->path): for an absolute gitdir, just its text; for a relative one, that
    /// joined to the entry as text, and as it resolves now.
    /// </param>
    /// <param name="WrittenFor">
    /// The worktree whose path the gitdir names exactly as Git writes it, or null if it isn't as Git writes one.
    /// Compared with a real path, so for an absolute gitdir that also means it names one through no symlink.
    /// </param>
    private sealed record GitEntry(string Entry, IReadOnlyList<string> Paths, string? WrittenFor);

    /// <summary>
    /// Whether <paramref name="entry"/> is directly in &lt;common&gt;/worktrees, and both are real directories.
    /// </summary>
    /// <remarks>Git deletes the entry at that path: a symlink in place of worktrees/ would lead it elsewhere.</remarks>
    private static bool IsEntryOf(string entry, string common) =>
        Path.GetDirectoryName(entry) == Worktrees(common)
            && Native.Stat(Worktrees(common), follow: false) is { IsDirectory: true }
            && Native.Stat(entry, follow: false) is { IsDirectory: true };

    private static string Worktrees(string common) => Path.Combine(common, "worktrees");

    /// <summary>Whether <paramref name="path"/> is strictly inside <see cref="Dir"/>, ignoring case.</summary>
    private bool Holds(string path) => path.StartsWith(Dir + "/", StringComparison.OrdinalIgnoreCase);

    private static PenException Refuse(string path, string why) =>
        new($"refusing to remove the worktree {Out.Field(path)}: {why}");
}
