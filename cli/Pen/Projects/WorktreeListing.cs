using Pen.GitProtection;
using Pen.Platform;

namespace Pen.Projects;

/// <summary>Reads a repo's main checkout and linked worktrees from its common git dir, without running Git.</summary>
/// <remarks>
/// <para>
/// Each linked worktree is &lt;common&gt;/worktrees/&lt;name&gt;/, whose gitdir file names the worktree's .git file
/// and whose HEAD names its branch or commit. A session can write any entry made after it started (only those present
/// at its start are mounted read-only), and the main checkout's sessions can write the main HEAD, so everything read
/// here is for display only: it's read as files, never through a symlink at the file, within a size limit, and never
/// trusted to name a path to act on.
/// </para>
/// <para>
/// Git lists worktrees the same way (main checkout first, then by path), so this matches git worktree list except
/// that an entry Git would skip or call prunable is still shown.
/// </para>
/// </remarks>
internal static class WorktreeListing
{
    /// <summary>The most entries of &lt;common&gt;/worktrees read; any beyond them aren't listed.</summary>
    internal const int MaxEntries = 1000;

    /// <summary>What <see cref="ListedWorktree.Head"/> is when HEAD is detached: a commit, not a branch.</summary>
    internal const string Detached = "(detached)";

    /// <summary>What <see cref="ListedWorktree.Head"/> is for a HEAD that's missing, unreadable or garbled.</summary>
    internal const string UnknownHead = "(unknown)";

    /// <summary>Reads the main checkout and the linked worktrees of the repo whose common git dir is
    /// <paramref name="commonGitDir"/>.</summary>
    /// <param name="commonGitDir">The main checkout's .git directory.</param>
    /// <param name="mainCheckout">The main checkout, listed first.</param>
    /// <returns>The main checkout, then the linked worktrees by path (ordinal).</returns>
    public static WorktreeList Read(string commonGitDir, string mainCheckout)
    {
        var main = new ListedWorktree(mainCheckout, ReadHead(Path.Combine(commonGitDir, "HEAD")),
            ListedWorktreeState.Present);
        var worktrees = Path.Combine(commonGitDir, "worktrees");
        var status = Native.Stat(worktrees, follow: false, out var missing);
        if (missing)
            return new([main], Listable: true, Truncated: false);
        // A link isn't followed out of the git dir, and Git keeps nothing but directories here.
        if (status is not { IsSymlink: false, IsDirectory: true })
            return new([main], Listable: false, Truncated: false);
        var entries = DirectoryListing.ReadOrNull(worktrees, MaxEntries + 1);
        if (entries is null)
            return new([main], Listable: false, Truncated: false);

        var linked = entries.Take(MaxEntries)
            .Select(entry => ReadEntry(Path.Combine(worktrees, entry.Name), entry))
            .OrderBy(worktree => worktree.Path, StringComparer.Ordinal);
        return new([main, .. linked], Listable: true, Truncated: entries.Count > MaxEntries);
    }

    /// <summary>Reads one entry of &lt;common&gt;/worktrees.</summary>
    /// <returns>
    /// The worktree its gitdir file names, with the .git dropped; or, when that can't be read (or the entry is a link
    /// or no directory), the entry itself as <see cref="ListedWorktreeState.Unreadable"/>.
    /// </returns>
    private static ListedWorktree ReadEntry(string entry, ListedEntry listed)
    {
        if (listed.IsLink || !listed.IsDirectory)
            return new(entry, UnknownHead, ListedWorktreeState.Unreadable);
        var head = ReadHead(Path.Combine(entry, "HEAD"));
        var gitFile = ReadValue(() => RepoScan.ReadPathFile(Path.Combine(entry, "gitdir"), ""));
        if (gitFile is null)
            return new(entry, head, ListedWorktreeState.Unreadable);
        // Git writes an absolute path unless worktree.useRelativePaths is set; a relative one is from the entry.
        var full = Path.GetFullPath(Path.IsPathRooted(gitFile) ? gitFile : Path.Combine(entry, gitFile)).TrimEnd('/');
        var path = full.EndsWith("/.git", StringComparison.Ordinal) ? full[..^"/.git".Length] : full;
        if (path.Length == 0)
            path = "/";
        // As Git decides it's prunable: nothing is at the .git path the entry names.
        var state = Path.Exists(full) ? ListedWorktreeState.Present : ListedWorktreeState.Prunable;
        return new(path, head, state);
    }

    /// <summary>Describes a HEAD file: its branch, <see cref="Detached"/> or <see cref="UnknownHead"/>.</summary>
    /// <returns>
    /// The branch, without refs/heads/; any other ref it names, as written; <see cref="Detached"/> for a commit ID;
    /// otherwise <see cref="UnknownHead"/>. The text is as read, for <see cref="Out.Field"/> to show.
    /// </returns>
    internal static string ReadHead(string path)
    {
        if (ReadValue(() => PathChecks.IsLink(path) ? null : RepoScan.ReadPathText(path)) is not { } text)
            return UnknownHead;
        var value = text.EndsWith('\n') ? text[..^1] : text;
        if (value.StartsWith("ref: ", StringComparison.Ordinal))
        {
            var target = value["ref: ".Length..].Trim();
            var branch = target.StartsWith("refs/heads/", StringComparison.Ordinal)
                ? target["refs/heads/".Length..]
                : target;
            return branch.Length == 0 || branch.Contains('\n') ? UnknownHead : branch;
        }
        return value.Length is 40 or 64 && value.All(char.IsAsciiHexDigitLower) ? Detached : UnknownHead;
    }

    /// <summary>Runs a read, taking a file that can't be read, or that's gone, as null.</summary>
    private static string? ReadValue(Func<string?> read)
    {
        try
        {
            return read();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>A repo's worktrees as <see cref="WorktreeListing.Read"/> found them.</summary>
/// <param name="Worktrees">The main checkout, then the linked worktrees by path.</param>
/// <param name="Listable">
/// False when &lt;common&gt;/worktrees is there but isn't a directory that can be listed (a symlink is one that
/// isn't), so only the main checkout is in <paramref name="Worktrees"/>.
/// </param>
/// <param name="Truncated">Whether it had more than <see cref="WorktreeListing.MaxEntries"/> entries.</param>
internal sealed record WorktreeList(IReadOnlyList<ListedWorktree> Worktrees, bool Listable, bool Truncated);

/// <summary>One worktree, as its files describe it, for display only.</summary>
/// <param name="Path">
/// The worktree's directory, as its entry names it; for <see cref="ListedWorktreeState.Unreadable"/>, the entry in
/// &lt;common&gt;/worktrees instead.
/// </param>
/// <param name="Head">
/// The branch, <see cref="WorktreeListing.Detached"/> or <see cref="WorktreeListing.UnknownHead"/>.
/// </param>
/// <param name="State">Whether the worktree is there.</param>
internal sealed record ListedWorktree(string Path, string Head, ListedWorktreeState State);

/// <summary>Whether a listed worktree is there, as its entry's files say.</summary>
internal enum ListedWorktreeState
{
    /// <summary>Its .git is there.</summary>
    Present,

    /// <summary>Nothing is at the .git path its entry names: deleted or moved without Git.</summary>
    Prunable,

    /// <summary>Its entry's gitdir file is missing, unreadable or garbled, or the entry isn't a directory.</summary>
    Unreadable,
}
