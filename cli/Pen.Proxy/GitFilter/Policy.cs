using System.Text;
using Pen.Shared.Git;

namespace Pen.Proxy.GitFilter;

/// <summary>
/// Decides which names the agent may create, write, rename or remove in an export: a git dir, or a submodule's
/// working tree.
/// </summary>
/// <remarks>
/// <para>
/// In a git dir it's an allowlist, so a name Git starts using later is refused and the agent's Git fails visibly
/// rather than letting it through. Directly in a git dir only files Git keeps history or state in, and the
/// directories it keeps data in, are allowed. Below those directories no name starts with a dot, which also rules out
/// every spelling of .git, except the few temporary names Git and the NFS client make. The submodules' git dirs under
/// modules/ that exist when the policy is made get the same rules relative to their own root, and the agent can't add
/// one. Nothing in a working tree may be named .git in any spelling.
/// </para>
/// <para>
/// Paths are relative to the export's root, or to the git dir for an export of a directory in it, with '/' between
/// components and names decoded strictly as UTF-8: callers must refuse names that aren't valid UTF-8 rather than
/// decode them lossily.
/// </para>
/// <para>
/// The host's file system may ignore case. Allowed names directly in a git dir match exactly, so another case of an
/// allowed name is refused rather than taken for it, and denied names below match ignoring ASCII case. APFS also folds
/// some non-ASCII characters onto ASCII (U+017F to "s", U+212A to "k"), so names in a git dir must be printable ASCII,
/// except below refs/ and logs/refs/, where Git writes ref names and their reflogs as given. There a folded name opens
/// another file in the same directory, and everything below those two is a ref or a reflog: no file there has a
/// content rule or is an index, no folding or normalization produces the leading dot the rules there refuse, and the
/// names refused there for making a repo are matched with that folding.
/// </para>
/// <para>
/// Git takes a directory holding a valid HEAD, objects and refs, or a HEAD, refs and a commondir naming another
/// directory's objects, for a git dir, and runs its config. Every directory in a git dir can hold a HEAD and refs, so
/// nothing below a git dir's root may be named objects or commondir, and a git dir's own HEAD, objects and refs can't
/// be removed or renamed away, or discovery would pass over it and take the directory around it for a bare repo.
/// </para>
/// <para>
/// A git dir's worktrees/ holds an entry for each linked worktree: the state Git keeps for that worktree alone (its
/// HEAD, index, per-worktree refs and reflogs, rebase and sequencer state), and the files that tie it to its
/// worktree and to the git dir (gitdir, commondir, locked, config.worktree). Only the entries the session's own
/// worktrees use may change, and in them only that state, by the entry rules; the rest of worktrees/, and every
/// other entry, is read-only, so the agent can't add, move, lock, repair or prune a worktree. An entry's own
/// submodules' git dirs, under its modules/, get the git dir rules when the entry may change.
/// </para>
/// <para>
/// The git dir's own root holds what all its worktrees share (objects, refs, packed-refs, reflogs of shared refs)
/// and the main worktree's own state. Served as a linked worktree's common dir, for a session that doesn't have the
/// main worktree, only what's shared may change: the main worktree's HEAD, index, per-worktree refs, reflog and
/// rebase state, and its submodules' git dirs, are read-only.
/// </para>
/// </remarks>
internal sealed class Policy
{
    /// <summary>Files directly in a git dir that hold history or state Git reads only as data.</summary>
    private static readonly HashSet<string> RootFiles = new(StringComparer.Ordinal)
    {
        "HEAD", "ORIG_HEAD", "FETCH_HEAD", "MERGE_HEAD", "MERGE_MSG", "MERGE_MODE", "MERGE_RR", "AUTO_MERGE",
        "CHERRY_PICK_HEAD", "REVERT_HEAD", "REBASE_HEAD", "COMMIT_EDITMSG", "TAG_EDITMSG", "SQUASH_MSG",
        "BISECT_LOG", "BISECT_START", "BISECT_TERMS", "BISECT_EXPECTED_REV", "BISECT_ANCESTORS_OK", "BISECT_NAMES",
        "BISECT_FIRST_PARENT", "BISECT_HEAD", "BISECT_RUN", "MERGE_AUTOSTASH", "index", "packed-refs",
        "packed-refs.new", "gc.pid", "gc.log", "shallow", "NOTES_EDITMSG", "NOTES_MERGE_PARTIAL", "NOTES_MERGE_REF",

        // ADD_EDIT.patch and addp-hunk-edit.diff are refused: host Git applies them to the host index after an edit.
    };

    /// <summary>Directories directly in a git dir that Git keeps only data in.</summary>
    private static readonly HashSet<string> DataDirs = new(StringComparer.Ordinal)
    {
        "objects", "refs", "logs", "rebase-merge", "rebase-apply", "sequencer", "rr-cache", "NOTES_MERGE_WORKTREE",
    };

    /// <summary>
    /// The files directly in a git dir that all its worktrees share: the rest of <see cref="RootFiles"/> are the
    /// worktree's own, which Git keeps in a linked worktree's entry.
    /// </summary>
    private static readonly HashSet<string> SharedRootFiles = new(StringComparer.Ordinal)
    {
        "packed-refs", "packed-refs.new", "gc.pid", "shallow",
    };

    /// <summary>The directories directly in a git dir that all its worktrees share.</summary>
    private static readonly HashSet<string> SharedDataDirs = new(StringComparer.Ordinal)
    {
        "objects", "refs", "logs", "rr-cache",
    };

    /// <summary>The directories directly in a linked worktree's entry that Git keeps that worktree's data in.</summary>
    private static readonly HashSet<string> EntryDataDirs = new(StringComparer.Ordinal)
    {
        "refs", "logs", "rebase-merge", "rebase-apply", "sequencer", "NOTES_MERGE_WORKTREE",
    };

    /// <summary>
    /// The directories under refs/ (and logs/refs/) that hold each worktree's own refs: in a linked worktree's entry,
    /// or for the main worktree in the git dir's own refs/. Lowercase, the way <see cref="FoldAsHost"/> folds a name,
    /// and matched ignoring ASCII case.
    /// </summary>
    private static readonly HashSet<string> PerWorktreeRefDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "bisect", "worktree", "rewritten",
    };

    /// <summary>Where a git dir keeps its linked worktrees' entries.</summary>
    private const string Worktrees = "worktrees";

    /// <summary>
    /// Names a git dir's own HEAD, objects and refs have, which make it one: without them, Git's discovery passes
    /// over it.
    /// </summary>
    private static readonly HashSet<string> GitDirMarkers = new(StringComparer.Ordinal) { "HEAD", "objects", "refs" };

    /// <summary>
    /// Names below a git dir's root that would let the directory holding them pass as a git dir, since any directory
    /// there can hold a HEAD and refs.
    /// </summary>
    private static readonly string[] RepoMakingNames = ["objects", "commondir"];

    /// <summary>The owner's read and write bits.</summary>
    private const uint OwnerReadWrite = 0x180;

    /// <summary>The owner's read, write and search bits.</summary>
    private const uint OwnerReadWriteSearch = 0x1C0;

    /// <summary>Where the files-backend moves a reflog while renaming its ref.</summary>
    private const string RenamedLog = "logs/refs/.tmp-renamed-log";

    private readonly bool _isWorkingTree;

    /// <summary>The submodules' git dirs relative to the export's git dir, longest first.</summary>
    private readonly string[] _submoduleGitDirs;

    /// <summary>The names of the entries in worktrees/ that may change, by the entry rules.</summary>
    private readonly HashSet<string> _worktrees;

    /// <summary>Whether the main worktree's own state in the git dir's root may change.</summary>
    private readonly bool _mainWorktree;

    private Policy(bool isWorkingTree, string[] submoduleGitDirs, HashSet<string> worktrees, bool mainWorktree)
    {
        _isWorkingTree = isWorkingTree;
        _submoduleGitDirs = submoduleGitDirs;
        _worktrees = worktrees;
        _mainWorktree = mainWorktree;
    }

    /// <summary>Gets the submodules' git dirs the policy found, relative to the git dir, innermost first.</summary>
    public IReadOnlyList<string> SubmoduleGitDirs => _submoduleGitDirs;

    /// <summary>
    /// Gets the git dirs the policy's rules apply to, relative to the export: "" for the export's own, then the
    /// submodules', then the entries of the linked worktrees that may change. None for a working tree.
    /// </summary>
    public IReadOnlyList<string> GitDirs => _isWorkingTree
        ? []
        : ["", .. _submoduleGitDirs,
            .. _worktrees.Order(StringComparer.Ordinal).Select(name => Worktrees + "/" + name)];

    /// <summary>Makes the policy for a git dir, recording the submodules' git dirs it holds now.</summary>
    /// <param name="files">What finds the submodules' git dirs (<see cref="IGitDirFiles.FindSubmoduleGitDirs"/>).
    /// </param>
    /// <param name="gitDir">The repo's git dir.</param>
    /// <param name="worktrees">
    /// The names of the entries in its worktrees/ that may change, by the entry rules: those of the session's own
    /// linked worktrees. Every other entry is read-only.
    /// </param>
    /// <param name="mainWorktree">
    /// Whether the main worktree's own state may change: false where the git dir is served as a linked worktree's
    /// common dir to a session that doesn't have the main worktree.
    /// </param>
    /// <returns>The policy, which keeps the submodules' git dirs it found for its lifetime.</returns>
    /// <remarks>
    /// What's under a directory the search skips (a symlink, or one it can't read) is refused. A submodule's git dir
    /// in what's read-only (the main worktree's modules/ without <paramref name="mainWorktree"/>, another entry's
    /// modules/) gets no rules of its own and stays read-only.
    /// </remarks>
    public static Policy ForGitDir(
        IGitDirFiles files,
        string gitDir,
        IReadOnlyCollection<string>? worktrees = null,
        bool mainWorktree = true)
    {
        HashSet<string> entries = new(worktrees ?? [], StringComparer.Ordinal);
        var submodules = files.FindSubmoduleGitDirs(gitDir)
            .Where(submodule => submodule.StartsWith("modules/", StringComparison.Ordinal)
                ? mainWorktree
                : EntryOf(submodule) is { } entry && entries.Contains(entry))
            .ToList();
        return new(false, LongestFirst(submodules), entries, mainWorktree);
    }

    /// <summary>Makes the policy for a submodule's working tree.</summary>
    public static Policy ForWorkingTree() => new(true, [], [], mainWorktree: true);

    /// <summary>
    /// Gets the git dir whose config gives the object format of a git dir the policy names: a linked worktree's entry
    /// has no config of its own, and uses the export's (its common dir's); any other uses its own.
    /// </summary>
    /// <param name="gitDir">A git dir relative to the export (<see cref="PathCheck.GitDir"/>).</param>
    /// <returns>The git dir with the config, relative to the export.</returns>
    public static string ConfigDirOf(string gitDir) => IsEntry(gitDir) ? "" : gitDir;

    /// <summary>Checks a change to one path: creating, writing or changing attributes of it.</summary>
    /// <param name="path">The path relative to the export.</param>
    /// <param name="isDirectory">Whether it is or will be a directory.</param>
    /// <remarks>Removing a path needs <see cref="CheckRemove"/>.</remarks>
    public PathCheck Check(string path, bool isDirectory)
    {
        if (!TrySplit(path, out var parts, out var refusal))
            return PathCheck.Refuse(refusal);
        return _isWorkingTree ? CheckInWorkingTree(path, parts) : CheckInGitDirs(parts, isDirectory);
    }

    /// <summary>Checks removing one path.</summary>
    /// <param name="path">The path relative to the export.</param>
    /// <param name="isDirectory">Whether it is a directory.</param>
    public PathCheck CheckRemove(string path, bool isDirectory)
    {
        var check = Check(path, isDirectory);
        return IsGitDirMarker(check)
            ? PathCheck.Refuse("a git dir's own HEAD, objects or refs, without which git would look for another repo")
            : check;
    }

    /// <summary>Checks changing one path's permission bits.</summary>
    /// <param name="path">The path relative to the export.</param>
    /// <param name="isDirectory">Whether it is a directory.</param>
    /// <param name="mode">The new permission bits.</param>
    /// <remarks>
    /// Git's discovery reads HEAD and searches objects and refs as their owner, the host user, and passes over a git
    /// dir it can't use that way, so a git dir's own HEAD must keep the owner's read and write bits, and its objects
    /// and refs the owner's read, write and search bits. Git keeps those bits whenever it changes their modes.
    /// </remarks>
    public PathCheck CheckMode(string path, bool isDirectory, uint mode)
    {
        var check = Check(path, isDirectory);
        var ownerNeeds = isDirectory ? OwnerReadWriteSearch : OwnerReadWrite;
        return IsGitDirMarker(check) && (mode & ownerNeeds) != ownerNeeds
            ? PathCheck.Refuse("a git dir's own HEAD, objects or refs its owner can't use, which git would pass over")
            : check;
    }

    /// <summary>Checks renaming one path to another.</summary>
    /// <param name="source">The path being renamed, relative to the export.</param>
    /// <param name="target">Its new path, relative to the export.</param>
    /// <param name="isDirectory">Whether the source is a directory.</param>
    /// <returns>The check of the target, refused if either path or the move itself is.</returns>
    /// <remarks>
    /// Git never renames a directory in a git dir, and moving one would carry its files past the checks their new
    /// paths need (a todo with exec lines into rebase-merge/, a forged object into objects/), so that's refused. The
    /// source is checked as <see cref="CheckRemove"/> checks it, so HEAD can be replaced by a rename onto it but not
    /// moved away.
    /// </remarks>
    public PathCheck CheckRename(string source, string target, bool isDirectory)
    {
        var from = CheckRemove(source, isDirectory);
        if (!from.IsAllowed)
            return PathCheck.Refuse($"from {source}: {from.Refusal}");
        var to = Check(target, isDirectory);
        if (!to.IsAllowed)
            return PathCheck.Refuse($"to {target}: {to.Refusal}");
        if (isDirectory && !_isWorkingTree)
            return PathCheck.Refuse("git never moves a directory in a git dir, and its files would skip their checks");
        return to;
    }

    /// <summary>Checks renaming a symlink.</summary>
    /// <param name="source">The symlink's path, relative to the export.</param>
    /// <param name="target">Its new path, relative to the export.</param>
    /// <returns>The check of the target, refused if either path or the move itself is.</returns>
    /// <remarks>
    /// Git never makes or moves one in a git dir, and one moved into place there could stand for HEAD or a ref with
    /// content no rule has read.
    /// </remarks>
    public PathCheck CheckRenameSymlink(string source, string target) => _isWorkingTree
        ? CheckRename(source, target, isDirectory: false)
        : PathCheck.Refuse("git never moves symlinks in a git dir");

    /// <summary>Checks making a symlink.</summary>
    /// <param name="path">The symlink's path, relative to the export.</param>
    /// <remarks>Git never makes one in a git dir, and one could lead host tools out of it.</remarks>
    public PathCheck CheckSymlink(string path) => _isWorkingTree
        ? Check(path, isDirectory: false)
        : PathCheck.Refuse("git never makes symlinks in a git dir");

    /// <summary>Checks making a hard link, which no export allows.</summary>
    /// <param name="source">The existing file, relative to the export.</param>
    /// <param name="link">The new name for it, relative to the export.</param>
    /// <returns>A refusal.</returns>
    /// <remarks>
    /// Two names for one file would let a write through a name the rules allow change a file under a name they don't,
    /// and the file server tracks one path per file.
    /// </remarks>
    public static PathCheck CheckHardLink(string source, string link) =>
        PathCheck.Refuse($"hard links aren't allowed (to {source} as {link})");

    /// <summary>
    /// Tells whether a hard link is Git moving a new object into place, which it tries before falling back to a
    /// rename, so refusing it needn't be logged.
    /// </summary>
    /// <param name="source">The existing file, relative to the export.</param>
    /// <param name="link">The new name for it, relative to the export.</param>
    public bool IsRoutineHardLink(string source, string link)
    {
        if (_isWorkingTree)
            return false;
        var from = Check(source, isDirectory: false);
        var to = Check(link, isDirectory: false);
        return from.IsInObjects && to.IsInObjects && from.GitDir == to.GitDir;
    }

    /// <summary>
    /// Finds whether a path is one of the files Git replaces by renaming a new one over it, which snapshots serve:
    /// a git dir's index, config, packed-refs, HEAD, AUTO_MERGE and other *_HEAD files, and the files below refs/,
    /// but no *.lock file. None in a working tree.
    /// </summary>
    /// <param name="path">The path relative to the export.</param>
    /// <param name="snapshot">The git dir it's in and what a whole version of it looks like, when the result is true.
    /// </param>
    /// <remarks>Reading isn't checked against the rules, so a file they refuse to change can still be one.</remarks>
    public bool TryGetSnapshotPath(string path, out SnapshotPath snapshot)
    {
        snapshot = default;
        if (_isWorkingTree || !TrySplit(path, out var parts, out _) || parts.Length == 0)
            return false;
        var (gitDir, depth) = FindGitDir(parts);
        var within = parts.AsSpan(depth);
        if (within.IsEmpty || within[^1].EndsWith(".lock", StringComparison.Ordinal))
            return false;
        SnapshotKind? kind = within switch
        {
            ["index"] => SnapshotKind.Index,
            ["config"] => SnapshotKind.Config,
            ["packed-refs"] => SnapshotKind.PackedRefs,
            ["HEAD" or "AUTO_MERGE"] => SnapshotKind.Ref,
            [var name] when name.EndsWith("_HEAD", StringComparison.Ordinal) => SnapshotKind.Ref,
            ["refs", _, ..] => SnapshotKind.Ref,
            _ => null,
        };
        if (kind is not { } found)
            return false;
        snapshot = new SnapshotPath(gitDir, found);
        return true;
    }

    /// <summary>Tells whether an allowed path is a git dir's own HEAD, objects or refs.</summary>
    private static bool IsGitDirMarker(PathCheck check) =>
        check is { IsAllowed: true, GitDir: not null } && GitDirMarkers.Contains(check.InGitDir);

    private static PathCheck CheckInWorkingTree(string path, string[] parts)
    {
        foreach (var part in parts)
        {
            if (DotGit.IsDotGit(part))
                return PathCheck.Refuse("a .git here is a repo host git would look inside and run the config of");
        }
        return PathCheck.Allow(gitDir: null, path, isIndex: false, hasContentRule: false, isInObjects: false);
    }

    private PathCheck CheckInGitDirs(string[] parts, bool isDirectory)
    {
        var (gitDir, depth) = FindGitDir(parts);
        var within = parts[depth..];
        var isEntry = IsEntry(gitDir);
        if (within.Length == 0)
        {
            return PathCheck.Refuse(depth == 0 ? "the git dir itself"
                : isEntry ? "a linked worktree's entry itself" : "a submodule's git dir itself");
        }
        var refusal = isEntry
            ? CheckInEntry(parts[1], within, isDirectory)
            : CheckInGitDir(within, isDirectory, shared: depth == 0 && !_mainWorktree);
        if (refusal is not null)
            return PathCheck.Refuse(refusal);

        var inGitDir = string.Join('/', within);
        return PathCheck.Allow(
            gitDir,
            inGitDir,
            isIndex: inGitDir == "index",
            hasContentRule: ContentRules.HasRule(inGitDir),
            isInObjects: within[0] == "objects");
    }

    /// <summary>
    /// Finds the innermost git dir a path is in: a submodule's, a linked worktree's entry, or the export's own.
    /// </summary>
    /// <returns>The git dir relative to the export ("" for its own), and how many names of the path it takes.</returns>
    private (string GitDir, int Depth) FindGitDir(string[] parts)
    {
        foreach (var gitDir in _submoduleGitDirs)
        {
            var rootParts = gitDir.Split('/');
            if (parts.Length >= rootParts.Length && parts.AsSpan(0, rootParts.Length).SequenceEqual(rootParts))
                return (gitDir, rootParts.Length);
        }
        if (parts is [Worktrees, var entry, ..])
            return (Worktrees + "/" + entry, 2);
        return ("", 0);
    }

    /// <summary>Tells whether a git dir relative to the export is a linked worktree's entry: worktrees/ and a name.
    /// </summary>
    private static bool IsEntry(string gitDir) =>
        gitDir.StartsWith(Worktrees + "/", StringComparison.Ordinal)
        && gitDir.IndexOf('/', Worktrees.Length + 1) < 0;

    /// <summary>Gets the name of the entry in worktrees/ a git dir relative to the export is in, or null.</summary>
    private static string? EntryOf(string gitDir)
    {
        if (!gitDir.StartsWith(Worktrees + "/", StringComparison.Ordinal))
            return null;
        var rest = gitDir[(Worktrees.Length + 1)..];
        var slash = rest.IndexOf('/');
        return slash < 0 ? rest : rest[..slash];
    }

    /// <summary>Checks a path relative to a linked worktree's entry.</summary>
    /// <param name="entry">The entry's name in worktrees/.</param>
    /// <param name="parts">The path's names below the entry.</param>
    /// <param name="isDirectory">Whether it is or will be a directory.</param>
    /// <returns>Null if it's allowed, otherwise why not.</returns>
    /// <remarks>
    /// Only the state Git keeps for that worktree alone: the root files the main worktree keeps in the git dir's root
    /// but for those all worktrees share, the per-worktree refs (refs/bisect, refs/worktree, refs/rewritten) and their
    /// reflogs, logs/HEAD, and the rebase, sequencer and notes-merge directories. gitdir, commondir, locked and
    /// config.worktree tie the entry to its worktree and its git dir, or are config, and stay as they are.
    /// </remarks>
    private string? CheckInEntry(string entry, string[] parts, bool isDirectory)
    {
        if (!_worktrees.Contains(entry))
            return "another worktree's entry, which only that worktree's own session may change";
        if (CheckNames(parts) is { } refusal)
            return refusal;
        if (parts is [var name])
        {
            if (isDirectory)
                return EntryDataDirs.Contains(name) ? null : "not a directory git keeps a worktree's data in";
            if (IsNfsSillyName(name))
                return null;
            var unlocked = name.EndsWith(".lock", StringComparison.Ordinal) ? name[..^".lock".Length] : name;
            return (RootFiles.Contains(unlocked) && !SharedRootFiles.Contains(unlocked)) || IsTemporaryIndex(unlocked)
                ? null
                : "not a file git keeps a worktree's history or state in";
        }
        var allowed = parts switch
        {
            ["refs", var kind, ..] => PerWorktreeRefDirs.Contains(kind),
            ["logs", "HEAD"] => !isDirectory,
            ["logs", "refs"] => isDirectory,
            ["logs", "refs", var kind, ..] => PerWorktreeRefDirs.Contains(kind),
            [var top, ..] => top is not ("refs" or "logs") && EntryDataDirs.Contains(top),
            _ => false,
        };
        if (!allowed)
            return "not where git keeps a worktree's own refs, reflogs or state";
        return CheckDotNames(parts, isDirectory);
    }

    /// <summary>Checks a path relative to the git dir it's in.</summary>
    /// <param name="parts">The path's names below the git dir.</param>
    /// <param name="isDirectory">Whether it is or will be a directory.</param>
    /// <param name="shared">
    /// Whether only what all the git dir's worktrees share may change: the git dir is served as a linked worktree's
    /// common dir, without its main worktree.
    /// </param>
    /// <returns>Null if it's allowed, otherwise why not.</returns>
    private static string? CheckInGitDir(string[] parts, bool isDirectory, bool shared) =>
        CheckInGitDir(parts, isDirectory) ?? (shared ? CheckShared(parts, isDirectory) : null);

    /// <summary>Checks a path relative to the git dir it's in, as a git dir with all its worktrees.</summary>
    /// <returns>Null if it's allowed, otherwise why not.</returns>
    private static string? CheckInGitDir(string[] parts, bool isDirectory)
    {
        if (CheckNames(parts) is { } invalid)
            return invalid;

        if (parts is [var name])
            return CheckDirectlyInGitDir(name, isDirectory);

        // Git's update-server-info writes info/refs for serving over dumb HTTP. The rest of info/ (attributes, exclude,
        // sparse-checkout) is what Git acts on.
        if (parts[0] == "info")
            return parts is [_, var file] && !isDirectory && IsInfoRefs(file) ? null : "not info/refs";
        if (!DataDirs.Contains(parts[0]))
            return "not in a directory git keeps data in";

        if (CheckDotNames(parts, isDirectory) is { } dotName)
            return dotName;

        if (parts is ["objects", var info, var objectsInfoFile, ..]
            && info.Equals("info", StringComparison.OrdinalIgnoreCase)
            && objectsInfoFile.Contains("alternates", StringComparison.OrdinalIgnoreCase))
        {
            return "alternates would point git at another object store";
        }
        return null;
    }

    /// <summary>
    /// Checks each name of a path relative to a git dir: printable ASCII but for ref names, no .git, and no objects or
    /// commondir below the git dir's root.
    /// </summary>
    /// <returns>Null if they pass, otherwise why not.</returns>
    private static string? CheckNames(string[] parts)
    {
        var refNamesFrom = parts switch
        {
            ["refs", ..] => 1,
            ["logs", "refs", ..] => 2,
            _ => parts.Length,
        };
        for (var i = 0; i < parts.Length; i++)
        {
            if (i < refNamesFrom ? !IsPrintableAscii(parts[i]) : !IsRefText(parts[i]))
                return "a name with characters git doesn't use there, which the host may fold onto another name";
            if (DotGit.IsDotGit(parts[i]))
                return "a .git in a git dir is a repo host git would find from inside it";
            if (i > 0 && IsRepoMakingName(parts[i]))
                return "an objects or commondir below a git dir's root would make the directory holding it a repo";
        }
        return null;
    }

    /// <summary>
    /// Checks the names below a directory git keeps data in: none starts with a dot but the few temporary names Git
    /// and the NFS client make.
    /// </summary>
    /// <returns>Null if they pass, otherwise why not.</returns>
    private static string? CheckDotNames(string[] parts, bool isDirectory)
    {
        var last = parts.Length - 1;
        for (var i = 1; i < parts.Length; i++)
        {
            if (parts[i].StartsWith('.') && !(i == last && !isDirectory && IsDotNameGitWrites(parts)))
                return "a name starting with a dot, which git doesn't make there";
        }
        return null;
    }

    /// <summary>
    /// Checks a path in a git dir served as a linked worktree's common dir, where only what its worktrees share may
    /// change: not the main worktree's own state.
    /// </summary>
    /// <returns>Null if it's shared, otherwise why it's refused.</returns>
    private static string? CheckShared(string[] parts, bool isDirectory)
    {
        var shared = parts switch
        {
            [var name] when isDirectory => SharedDataDirs.Contains(name),
            [var name] => IsNfsSillyName(name)
                || SharedRootFiles.Contains(name.EndsWith(".lock", StringComparison.Ordinal)
                    ? name[..^".lock".Length]
                    : name),
            ["refs", var kind, ..] => !IsPerWorktreeRefDir(kind),
            ["logs", "refs", var kind, ..] => !IsPerWorktreeRefDir(kind),
            ["logs", "refs"] => true,
            // Shared reflogs are all under logs/refs/: logs/HEAD, and any other spelling of refs the host may fold
            // onto it, is the main worktree's.
            ["logs", var name] => !isDirectory && IsNfsSillyName(name),
            ["logs", ..] => false,
            ["info", ..] => true,
            [var top, ..] => SharedDataDirs.Contains(top),
            _ => false,
        };
        return shared
            ? null
            : "the main worktree's own state, which only a session with the main worktree may change";
    }

    /// <summary>Checks a name directly in a git dir.</summary>
    /// <returns>Null if it's allowed, otherwise why not.</returns>
    private static string? CheckDirectlyInGitDir(string name, bool isDirectory)
    {
        if (isDirectory)
            return DataDirs.Contains(name) ? null : "not a directory git keeps data in";
        if (IsNfsSillyName(name))
            return null;
        var unlocked = name.EndsWith(".lock", StringComparison.Ordinal) ? name[..^".lock".Length] : name;
        return RootFiles.Contains(unlocked) || IsTemporaryIndex(unlocked)
            ? null
            : "not a file git keeps history or state in";
    }

    /// <summary>
    /// Tells whether a file whose name starts with a dot, below a directory git keeps data in, is one git or the NFS
    /// client makes: a silly rename anywhere, repack's temporary packs, or a reflog being renamed.
    /// </summary>
    private static bool IsDotNameGitWrites(string[] parts) =>
        IsNfsSillyName(parts[^1])
        || (parts is ["objects", "pack", var pack] && IsTemporaryPack(pack))
        || string.Join('/', parts) == RenamedLog;

    /// <summary>
    /// Tells whether a name is one the Linux NFS client renames a file to when it's removed while open: ".nfs" and
    /// 24 lowercase hex digits. It removes the file after the last close.
    /// </summary>
    private static bool IsNfsSillyName(string name) =>
        name.Length == ".nfs".Length + 24
        && name.StartsWith(".nfs", StringComparison.Ordinal)
        && !name.AsSpan(".nfs".Length).ContainsAnyExcept("0123456789abcdef");

    /// <summary>Tells whether a name is one of repack's temporary packs: ".tmp-", its pid, '-' and the rest.</summary>
    private static bool IsTemporaryPack(string name)
    {
        if (!name.StartsWith(".tmp-", StringComparison.Ordinal))
            return false;
        var pid = name.AsSpan(".tmp-".Length);
        var dash = pid.IndexOf('-');
        return dash > 0 && !pid[..dash].ContainsAnyExceptInRange('0', '9');
    }

    /// <summary>
    /// Tells whether a name is one of Git's temporary indexes: git stash's "index.stash.&lt;pid&gt;", or git commit's
    /// "next-index-&lt;pid&gt;" for committing some paths.
    /// </summary>
    private static bool IsTemporaryIndex(string name) =>
        IsPrefixThenNumber(name, "index.stash.") || IsPrefixThenNumber(name, "next-index-");

    private static bool IsPrefixThenNumber(string name, string prefix) =>
        name.Length > prefix.Length
        && name.StartsWith(prefix, StringComparison.Ordinal)
        && !name.AsSpan(prefix.Length).ContainsAnyExceptInRange('0', '9');

    /// <summary>Tells whether a name in info/ is info/refs or the temporary file Git writes it through.</summary>
    private static bool IsInfoRefs(string name)
    {
        if (name == "refs")
            return true;
        const string Prefix = "refs_";
        return name.Length == Prefix.Length + 6
            && name.StartsWith(Prefix, StringComparison.Ordinal)
            && name[Prefix.Length..].All(char.IsAsciiLetterOrDigit);
    }

    /// <summary>
    /// Tells whether a name opens objects or commondir on the host: in any ASCII case, with U+017F for "s", which
    /// APFS folds onto it, and with the code points HFS+ ignores anywhere.
    /// </summary>
    /// <remarks>
    /// APFS ignores case and normalization, and of all the code points it takes none but U+017F as one of these
    /// names' letters, alone or beside a letter. Canonical decomposition maps no other code point onto them.
    /// </remarks>
    private static bool IsRepoMakingName(string name) =>
        name.Length >= "objects".Length
        && FoldAsHost(name) is { } folded
        && RepoMakingNames.Contains(folded, StringComparer.Ordinal);

    /// <summary>
    /// Tells whether a name below refs/ opens one of the per-worktree ref directories on the host: in any ASCII case,
    /// with U+017F for "s" and U+212A for "k", which APFS folds onto them, and with the code points HFS+ ignores
    /// anywhere.
    /// </summary>
    private static bool IsPerWorktreeRefDir(string name) =>
        FoldAsHost(name) is { } folded && PerWorktreeRefDirs.Contains(folded);

    /// <summary>
    /// Folds a name the way a host that ignores case and normalization may: ASCII to lowercase, U+017F to "s",
    /// U+212A to "k", and without the code points HFS+ ignores.
    /// </summary>
    /// <returns>
    /// The folded name, or null if it holds malformed text or another code point, which folds onto no ASCII name.
    /// </returns>
    private static string? FoldAsHost(string name)
    {
        var folded = new StringBuilder(name.Length);
        var rest = name.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out var used) is not System.Buffers.OperationStatus.Done)
                return null;
            rest = rest[used..];
            if (DotGit.IsHfsIgnored(rune.Value))
                continue;
            if (rune.Value == 0x017F)
                folded.Append('s');
            else if (rune.Value == 0x212A)
                folded.Append('k');
            else if (rune.IsAscii)
                folded.Append(char.ToLowerInvariant((char)rune.Value));
            else
                return null;
        }
        return folded.ToString();
    }

    private static bool IsPrintableAscii(string name) => !name.AsSpan().ContainsAnyExceptInRange(' ', '~');

    /// <summary>
    /// Tells whether a name below refs/ or logs/refs/ holds only text Git allows in ref names, as Unicode: no
    /// control characters (C1 included, which some terminals act on), malformed text or replacement characters.
    /// </summary>
    private static bool IsRefText(string name)
    {
        var rest = name.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out var used) is not System.Buffers.OperationStatus.Done)
                return false;
            if (rune.Value is < ' ' or (>= 0x7F and <= 0x9F) or 0xFFFD)
                return false;
            rest = rest[used..];
        }
        return true;
    }

    /// <summary>Splits a path relative to the export into its names.</summary>
    /// <returns>False for a path that isn't a plain relative one: empty names, ".", ".." or a NUL.</returns>
    private static bool TrySplit(string path, out string[] parts, out string refusal)
    {
        parts = path.Length == 0 ? [] : path.Split('/');
        refusal = "";
        foreach (var part in parts)
        {
            if (part is "" or "." or ".." || part.Contains('\0'))
            {
                refusal = "not a plain relative path";
                return false;
            }
        }
        return true;
    }

    /// <summary>Orders git dirs longest first, so a path is matched to the innermost git dir it's in.</summary>
    private static string[] LongestFirst(IReadOnlyList<string> gitDirs) =>
        [.. gitDirs.OrderByDescending(dir => dir.Length).ThenBy(dir => dir, StringComparer.Ordinal)];
}

/// <summary>What a policy decided about a path, and the checks a change to it still needs when allowed.</summary>
internal readonly record struct PathCheck
{
    /// <summary>Gets why the change is refused, worded to follow the path, or null if it's allowed.</summary>
    public string? Refusal { get; private init; }

    /// <summary>Gets whether the change is allowed by name.</summary>
    public bool IsAllowed => Refusal is null;

    /// <summary>
    /// Gets the git dir the path is in, relative to the export's git dir ("" for that one, "modules/sub" for a
    /// submodule's), or null in a working tree or when refused.
    /// </summary>
    public string? GitDir { get; private init; }

    /// <summary>Gets the path relative to <see cref="GitDir"/>, or to the export in a working tree.</summary>
    public string InGitDir { get; private init; }

    /// <summary>Gets whether the path is a git dir's index, which may only be replaced by a checked rename.</summary>
    public bool IsIndex { get; private init; }

    /// <summary>
    /// Gets whether <see cref="ContentRules"/> has a rule for what the file holds, to check on writes and renames.
    /// </summary>
    public bool HasContentRule { get; private init; }

    /// <summary>
    /// Gets whether the path is under a git dir's objects/, where a loose object the server didn't create can't be
    /// rewritten in place.
    /// </summary>
    public bool IsInObjects { get; private init; }

    internal static PathCheck Refuse(string refusal) => new() { Refusal = refusal, InGitDir = "" };

    internal static PathCheck Allow(
        string? gitDir, string inGitDir, bool isIndex, bool hasContentRule, bool isInObjects)
    {
        return new()
        {
            GitDir = gitDir,
            InGitDir = inGitDir,
            IsIndex = isIndex,
            HasContentRule = hasContentRule,
            IsInObjects = isInObjects,
        };
    }
}
