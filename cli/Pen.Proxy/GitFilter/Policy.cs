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

    private Policy(bool isWorkingTree, string[] submoduleGitDirs)
    {
        _isWorkingTree = isWorkingTree;
        _submoduleGitDirs = submoduleGitDirs;
    }

    /// <summary>Gets the submodules' git dirs the policy found, relative to the git dir, innermost first.</summary>
    public IReadOnlyList<string> SubmoduleGitDirs => _submoduleGitDirs;

    /// <summary>
    /// Gets the git dirs the policy's rules apply to, relative to the export: "" for the export's own, then the
    /// submodules'. None for a working tree.
    /// </summary>
    public IReadOnlyList<string> GitDirs => _isWorkingTree ? [] : ["", .. _submoduleGitDirs];

    /// <summary>Makes the policy for a git dir, recording the submodules' git dirs it holds now.</summary>
    /// <param name="files">What finds the submodules' git dirs (<see cref="IGitDirFiles.FindSubmoduleGitDirs"/>).
    /// </param>
    /// <param name="gitDir">The repo's git dir.</param>
    /// <returns>The policy, which keeps the submodules' git dirs it found for its lifetime.</returns>
    /// <remarks>What's under a directory the search skips (a symlink, or one it can't read) is refused.</remarks>
    public static Policy ForGitDir(IGitDirFiles files, string gitDir) =>
        new(false, LongestFirst(files.FindSubmoduleGitDirs(gitDir)));

    /// <summary>Makes the policy for a submodule's working tree.</summary>
    public static Policy ForWorkingTree() => new(true, []);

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
        if (within.Length == 0)
            return PathCheck.Refuse(depth == 0 ? "the git dir itself" : "a submodule's git dir itself");
        if (CheckInGitDir(within, isDirectory) is { } refusal)
            return PathCheck.Refuse(refusal);

        var inGitDir = string.Join('/', within);
        return PathCheck.Allow(
            gitDir,
            inGitDir,
            isIndex: inGitDir == "index",
            hasContentRule: ContentRules.HasRule(inGitDir),
            isInObjects: within[0] == "objects");
    }

    /// <summary>Finds the innermost git dir a path is in.</summary>
    /// <returns>The git dir relative to the export ("" for its own), and how many names of the path it takes.</returns>
    private (string GitDir, int Depth) FindGitDir(string[] parts)
    {
        foreach (var gitDir in _submoduleGitDirs)
        {
            var rootParts = gitDir.Split('/');
            if (parts.Length >= rootParts.Length && parts.AsSpan(0, rootParts.Length).SequenceEqual(rootParts))
                return (gitDir, rootParts.Length);
        }
        return ("", 0);
    }

    /// <summary>Checks a path relative to the git dir it's in.</summary>
    /// <returns>Null if it's allowed, otherwise why not.</returns>
    private static string? CheckInGitDir(string[] parts, bool isDirectory)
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

        if (parts is [var name])
            return CheckDirectlyInGitDir(name, isDirectory);

        // Git's update-server-info writes info/refs for serving over dumb HTTP. The rest of info/ (attributes, exclude,
        // sparse-checkout) is what Git acts on.
        if (parts[0] == "info")
            return parts is [_, var file] && !isDirectory && IsInfoRefs(file) ? null : "not info/refs";
        if (!DataDirs.Contains(parts[0]))
            return "not in a directory git keeps data in";

        var last = parts.Length - 1;
        for (var i = 1; i < parts.Length; i++)
        {
            if (parts[i].StartsWith('.') && !(i == last && !isDirectory && IsDotNameGitWrites(parts)))
                return "a name starting with a dot, which git doesn't make there";
        }

        if (parts is ["objects", var info, var objectsInfoFile, ..]
            && info.Equals("info", StringComparison.OrdinalIgnoreCase)
            && objectsInfoFile.Contains("alternates", StringComparison.OrdinalIgnoreCase))
        {
            return "alternates would point git at another object store";
        }
        return null;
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
    private static bool IsRepoMakingName(string name)
    {
        if (name.Length < "objects".Length)
            return false;
        var folded = new StringBuilder(name.Length);
        var rest = name.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out var rune, out var used) is not System.Buffers.OperationStatus.Done)
                return false;
            rest = rest[used..];
            if (DotGit.IsHfsIgnored(rune.Value))
                continue;
            if (rune.Value == 0x017F)
                folded.Append('s');
            else if (rune.IsAscii)
                folded.Append(char.ToLowerInvariant((char)rune.Value));
            else
                return false;
        }
        return RepoMakingNames.Contains(folded.ToString(), StringComparer.Ordinal);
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
