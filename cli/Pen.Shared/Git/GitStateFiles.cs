namespace Pen.Shared.Git;

/// <summary>
/// The files directly in a git dir that hold history or state Git reads only as data: the git filter lets the agent
/// write them, and pen refuses config that includes one.
/// </summary>
internal static class GitStateFiles
{
    /// <summary>Gets their names.</summary>
    /// <remarks>ADD_EDIT.patch and addp-hunk-edit.diff aren't among them: host Git applies them to the host index after
    /// an edit.</remarks>
    public static IReadOnlySet<string> Names { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "HEAD", "ORIG_HEAD", "FETCH_HEAD", "MERGE_HEAD", "MERGE_MSG", "MERGE_MODE", "MERGE_RR", "MERGE_LABELS",
        "AUTO_MERGE", "CHERRY_PICK_HEAD", "REVERT_HEAD", "REBASE_HEAD", "COMMIT_EDITMSG", "TAG_EDITMSG", "SQUASH_MSG",
        "BISECT_LOG", "BISECT_START", "BISECT_TERMS", "BISECT_EXPECTED_REV", "BISECT_ANCESTORS_OK", "BISECT_NAMES",
        "BISECT_FIRST_PARENT", "BISECT_HEAD", "BISECT_RUN", "BISECT_RESET_WHEN_FOUND", "MERGE_AUTOSTASH", "index",
        "packed-refs", "packed-refs.new", "gc.pid", "gc.log", "shallow", "NOTES_EDITMSG", "NOTES_MERGE_PARTIAL",
        "NOTES_MERGE_REF",
    };

    /// <summary>
    /// Tells whether <paramref name="name"/>, directly in a git dir, is one the git filter lets the agent write: one of
    /// <see cref="Names"/> or its lock, one of Git's temporary indexes, or a name the Linux NFS client renames a
    /// removed file to.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <param name="ignoreCase">
    /// Whether to match ignoring ASCII case, as a file system that folds case opens the same file by either.
    /// </param>
    public static bool IsWritable(string name, bool ignoreCase = false)
    {
        if (IsNfsSillyName(name))
            return true;
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var unlocked = name.EndsWith(".lock", comparison) ? name[..^".lock".Length] : name;
        if (IsTemporaryIndex(unlocked, comparison))
            return true;
        if (!ignoreCase)
            return Names.Contains(unlocked);
        foreach (var known in Names)
        {
            if (string.Equals(known, unlocked, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Tells whether a name is one the Linux NFS client renames a file to when it's removed while open: ".nfs" and
    /// 24 lowercase hex digits. It removes the file after the last close.
    /// </summary>
    public static bool IsNfsSillyName(string name) =>
        name.Length == ".nfs".Length + 24
        && name.StartsWith(".nfs", StringComparison.Ordinal)
        && !name.AsSpan(".nfs".Length).ContainsAnyExcept("0123456789abcdef");

    /// <summary>
    /// Tells whether a name is one of Git's temporary indexes: git stash's "index.stash.&lt;pid&gt;", or git commit's
    /// "next-index-&lt;pid&gt;" for committing some paths.
    /// </summary>
    public static bool IsTemporaryIndex(string name) => IsTemporaryIndex(name, StringComparison.Ordinal);

    private static bool IsTemporaryIndex(string name, StringComparison comparison) =>
        IsPrefixThenNumber(name, "index.stash.", comparison) || IsPrefixThenNumber(name, "next-index-", comparison);

    private static bool IsPrefixThenNumber(string name, string prefix, StringComparison comparison) =>
        name.Length > prefix.Length
        && name.StartsWith(prefix, comparison)
        && !name.AsSpan(prefix.Length).ContainsAnyExceptInRange('0', '9');
}
