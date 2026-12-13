using System.Runtime.InteropServices;
using System.Text;
using Pen.Platform;
using Pen.Shared.Git;
using Pen.Shared.Text;

namespace Pen.GitProtection;

/// <summary>
/// Moves aside, or removes, what the .git check flags: renames to a free "….pen-quarantine" name, and removal of a
/// symlink.
/// </summary>
internal static class GitQuarantine
{
    /// <summary>The suffix of the names the check renames things to.</summary>
    public const string Suffix = ".pen-quarantine";

    /// <summary>
    /// Picks the root to reach <paramref name="path"/> from for <see cref="Move"/> and
    /// <see cref="FileModes.TryMakeListable"/>: the deepest of <paramref name="roots"/>, directories Pen trusts, that
    /// holds it, or else its parent, opened as named as a rename by path would.
    /// </summary>
    internal static TrustedRoot RootFor(IEnumerable<TrustedRoot> roots, string path)
    {
        TrustedRoot? found = null;
        foreach (var root in roots)
        {
            if (root.Path != path && PathChecks.IsInside(root.Path, path)
                && (found is null || root.Path.Length > found.Path.Length))
            {
                found = root;
            }
        }
        return found ?? TrustedRoot.AsNamed(Paths.GetParent(path));
    }

    /// <summary>
    /// Renames <paramref name="path"/>, below <paramref name="root"/>, to a free "….pen-quarantine" name.
    /// <paramref name="breakLayout"/> is for a .git directory, whose HEAD goes too: renamed, it would still look like a
    /// bare repo to git.
    /// </summary>
    /// <param name="root">A directory Pen trusts, holding <paramref name="path"/>.</param>
    /// <param name="path">What to rename.</param>
    /// <param name="why">Why, for the warning.</param>
    /// <param name="breakLayout">Whether to rename the HEAD inside it too.</param>
    /// <param name="clearDenial">
    /// Where the rename of <paramref name="path"/> is denied (EACCES or EPERM), what may clear what denies it, given
    /// the directory holding it, open, and its name there; it tells whether it changed anything, and if it did the
    /// rename is tried once more. Null leaves a denied rename failed.
    /// </param>
    /// <returns>
    /// The rename made, or a <see cref="Quarantined.Failed"/> whose Why says it couldn't be moved.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The rename, and the HEAD's, happen in the directory reached from <paramref name="root"/> without following a
    /// symlink (<see cref="Native.OpenParentBelow"/>): another session's agent in the same tree could swap a
    /// directory on the way for a symlink after the walk that found the path, and a rename by path would then move
    /// whatever that leads to, outside the project. Where a directory on the way is a symlink now, it fails.
    /// </para>
    /// <para>This is never fatal: the rest still gets checked, and the warning names what couldn't be moved.</para>
    /// </remarks>
    internal static Quarantined Move(
        TrustedRoot root,
        string path,
        string why,
        bool breakLayout,
        Func<SafeHandle, string, bool>? clearDenial = null)
    {
        try
        {
            using var parent = root.OpenParentBelow(path);
            return MoveFrom(parent, path, why, breakLayout, clearDenial);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return CouldNotMove(path, why, exception);
        }
    }

    /// <summary>
    /// Renames <paramref name="path"/>, in the directory open as <paramref name="parent"/>, to a free
    /// "….pen-quarantine" name there, as <see cref="Move"/> does from a root.
    /// </summary>
    /// <param name="parent">The directory that holds <paramref name="path"/>, reached without following a symlink.
    /// </param>
    /// <param name="path">What to rename.</param>
    /// <param name="why">Why, for the warning.</param>
    /// <returns>
    /// The rename made, or a <see cref="Quarantined.Failed"/> whose Why says it couldn't be moved.
    /// </returns>
    internal static Quarantined MoveIn(SafeHandle parent, string path, string why)
    {
        try
        {
            return MoveFrom(parent, path, why, breakLayout: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return CouldNotMove(path, why, exception);
        }
    }

    /// <summary>Renames <paramref name="path"/> in <paramref name="parent"/>, as <see cref="Move"/> does.</summary>
    private static Quarantined.Moved MoveFrom(
        SafeHandle parent,
        string path,
        string why,
        bool breakLayout,
        Func<SafeHandle, string, bool>? clearDenial = null)
    {
        var name = Path.GetFileName(path);
        string toName;
        try
        {
            toName = RenameToFreeName(parent, name);
        }
        catch (IOException exception) when (clearDenial is not null && Native.IsPermissionDenied(exception))
        {
            if (!clearDenial(parent, name))
                throw;
            toName = RenameToFreeName(parent, name);
        }
        var to = Path.Combine(Paths.GetParent(path), toName);
        var inner = breakLayout ? MoveHeadAside(parent, toName, to) : null;
        return new(path, to, why, inner);
    }

    /// <summary>The failure for a rename of <paramref name="path"/> that <paramref name="exception"/> stopped.
    /// </summary>
    private static Quarantined.Failed CouldNotMove(string path, string why, Exception exception)
    {
        // Native.RenameIn's message is strerror's.
        var reason = exception is UnauthorizedAccessException denied
            ? Out.DescribePermissionDenied(denied)
            : exception.Message;
        return new(path, $"{why}. COULD NOT MOVE IT ({reason}): don't run git here until you've dealt with it");
    }

    /// <summary>
    /// Removes the symlink <paramref name="path"/>, below <paramref name="root"/>, the project dir, keeping what it
    /// held for the warning.
    /// </summary>
    /// <returns>
    /// The removal made, or a <see cref="Quarantined.Failed"/> whose Why says it couldn't be removed.
    /// </returns>
    /// <remarks>
    /// Renamed, a symlink would lead to the same place, so it's removed instead: it holds no data. Only a symlink is
    /// ever removed, in the directory reached from <paramref name="root"/> without following a symlink
    /// (<see cref="Native.RemoveSymlink"/>), so another session's agent can't swap a directory on the way for one
    /// that leads elsewhere. Anything but a symlink there now is left, and the removal fails. Like
    /// <see cref="Move"/>, this is never fatal.
    /// </remarks>
    internal static Quarantined RemoveLink(TrustedRoot root, string path, string why)
    {
        try
        {
            var target = root.RemoveSymlink(path);
            return StrictUtf8.DecodeOrNull(target) is { } text
                ? new Quarantined.LinkRemoved(path, why, text)
                : new Quarantined.LinkRemoved(path, why, EscapeTarget(target), LinkTargetEscaped: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var reason = exception is UnauthorizedAccessException denied
                ? Out.DescribePermissionDenied(denied)
                : exception.Message;
            return new Quarantined.Failed(path, $"{why}. COULD NOT REMOVE IT ({reason}): " +
                "don't run git here until you've dealt with it");
        }
    }

    /// <summary>Shows a target that isn't valid UTF-8: octal escapes for all but printable ASCII.</summary>
    private static string EscapeTarget(byte[] target)
    {
        var text = new StringBuilder();
        foreach (var value in target)
        {
            if (value is >= 0x20 and < 0x7f && value != (byte)'\\')
                text.Append((char)value);
            else
                text.Append('\\').Append(Convert.ToString(value, 8).PadLeft(3, '0'));
        }
        return text.ToString();
    }

    /// <summary>
    /// Renames the HEAD inside a .git directory that was just moved to <paramref name="movedName"/> in
    /// <paramref name="parent"/>, whose path is <paramref name="moved"/>.
    /// </summary>
    /// <returns>The rename made, or null if it isn't a real directory, can't be searched or has no HEAD.</returns>
    private static InnerRename? MoveHeadAside(SafeHandle parent, string movedName, string moved)
    {
        using var directory = Native.OpenDirectoryIn(parent, movedName);
        if (directory is null || Native.StatIn(directory, "HEAD") is null)
            return null;
        var headTo = RenameToFreeName(directory, "HEAD");
        return new(Path.Combine(moved, "HEAD"), Path.Combine(moved, headTo));
    }

    /// <summary>Renames <paramref name="name"/> in <paramref name="directory"/> to a free name beside it.</summary>
    /// <returns>
    /// name.pen-quarantine, or the first of name.pen-quarantine-2, -3, … that nothing had, with dotgit for name where
    /// that would still be a spelling of .git (<see cref="NameToQuarantine"/>).
    /// </returns>
    /// <exception cref="IOException">The rename failed for another reason than the name being taken.</exception>
    /// <remarks>
    /// Each rename refuses to replace what has the name (<see cref="Native.TryRenameNoReplaceIn"/>), so something made
    /// with a name between the look and the rename isn't lost: the next name is tried.
    /// </remarks>
    private static string RenameToFreeName(SafeHandle directory, string name)
    {
        var start = NameToQuarantine(name);
        var to = start + Suffix;
        var next = 2;
        while (Native.StatIn(directory, to) is not null || !Native.TryRenameNoReplaceIn(directory, name, to))
            to = $"{start}{Suffix}-{next++}";
        return to;
    }

    /// <summary>Finds a name beside <paramref name="path"/> to quarantine it under.</summary>
    /// <returns>
    /// path.pen-quarantine, or the first of path.pen-quarantine-2, -3, … that nothing has, as
    /// <see cref="RenameToFreeName"/> names it.
    /// </returns>
    internal static string FreeName(string path)
    {
        var parent = Paths.GetParent(path);
        return Path.Combine(parent,
            FirstFreeName(Path.GetFileName(path), name => PathChecks.ExistsOrIsLink(Path.Combine(parent, name))));
    }

    /// <summary>
    /// Finds a name beside <paramref name="name"/>, in the directory open as <paramref name="directory"/>, to
    /// quarantine it under, as <see cref="FreeName"/> does by path.
    /// </summary>
    /// <returns>The name, in that directory.</returns>
    internal static string FreeNameIn(SafeHandle directory, string name) =>
        FirstFreeName(name, taken => Native.StatIn(directory, taken) is not null);

    /// <summary>
    /// Gives name.pen-quarantine, or the first of name.pen-quarantine-2, -3, … that <paramref name="isTaken"/> says
    /// nothing has, as <see cref="RenameToFreeName"/> names it.
    /// </summary>
    private static string FirstFreeName(string name, Func<string, bool> isTaken)
    {
        var start = NameToQuarantine(name);
        var to = start + Suffix;
        for (var i = 2; isTaken(to); i++)
            to = $"{start}{Suffix}-{i}";
        return to;
    }

    /// <summary>Gives the start of the name <paramref name="name"/> is quarantined under.</summary>
    /// <returns>
    /// <paramref name="name"/>, or dotgit where it with <see cref="Suffix"/> would still be a spelling of .git.
    /// </returns>
    /// <remarks>
    /// NTFS's rules read ".git" before a ':' or '\' as .git whatever follows (<see cref="DotGit"/>), so .git:x moved to
    /// .git:x.pen-quarantine would still be a repo to every check, and the next start would refuse it. The proxy's
    /// watcher names those dotgit too.
    /// </remarks>
    internal static string NameToQuarantine(string name) => DotGit.IsDotGit(name + Suffix) ? "dotgit" : name;
}
