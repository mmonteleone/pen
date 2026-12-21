using System.Runtime.InteropServices;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Win32.SafeHandles;
using Pen.Platform;

namespace Pen.Homes;

/// <summary>Looks at and walks down a pinned home through descriptors: never following a symlink, never crossing
/// into a directory on another device, and never opening anything but regular files and directories.</summary>
internal static class HomeTree
{
    /// <summary>The most names Pen lists of a home's directory: one with more counts as one whose names couldn't be
    /// listed.</summary>
    public const int MaxNames = 100_000;

    /// <summary>Looks at <paramref name="name"/> in the home's directory open as <paramref name="directory"/>.
    /// </summary>
    /// <param name="home">The home.</param>
    /// <param name="directory">A directory of the home, open to search it.</param>
    /// <param name="name">The name in it, looked up as written: on a file system that folds names, what's found
    /// may be there under another spelling.</param>
    /// <param name="listNames">Whether a directory's names are listed.</param>
    /// <param name="entered">A directory found there, open to search it, which the caller disposes; null for
    /// anything else.</param>
    /// <returns>What's there.</returns>
    /// <remarks>A regular file is opened without following a symlink and without blocking, checked to be the file
    /// looked at, and fingerprinted from that descriptor; a symlink or special file is never opened.</remarks>
    public static HomeLook Look(
        PinnedHome home,
        SafeHandle directory,
        string name,
        bool listNames,
        out SafeFileHandle? entered)
    {
        entered = null;
        var status = Native.StatIn(directory, name, out var missing);
        if (status is not { } found)
            return new(missing ? ObservedEntry.Missing : ObservedEntry.Inaccessible, null, IsMountPoint: false);
        if (found.IsSymlink)
            return new(ObservedEntry.Symlink, found, IsMountPoint: false);
        if (found.IsDirectory)
        {
            if (found.Device != home.Device)
                return new(ObservedEntry.Inaccessible, found, IsMountPoint: true);
            entered = OpenSame(directory, name, found);
            if (entered is null)
                return new(ObservedEntry.Inaccessible, found, IsMountPoint: false);
            if (!listNames)
                return new(ObservedEntry.OfDirectory(null), found, IsMountPoint: false);
            return new(ObservedEntry.OfDirectory(ListNames(entered)), found, IsMountPoint: false);
        }
        if (!found.IsRegularFile)
            return new(ObservedEntry.Special, found, IsMountPoint: false);
        return LookAtFile(directory, name, found);
    }

    /// <summary>Opens the home's directory at <paramref name="path"/>, from the home down.</summary>
    /// <param name="home">The home.</param>
    /// <param name="path">A home-relative path, or <see cref="HomePath.Root"/> for the home itself.</param>
    /// <param name="below">Where it can't be opened, what that makes each path below it:
    /// <see cref="ObservedKind.Missing"/> where a directory on the way is gone,
    /// <see cref="ObservedKind.BlockedParent"/> where one is something else (a symlink, a file or a mount), and
    /// <see cref="ObservedKind.Inaccessible"/> where one couldn't be looked at or entered.</param>
    /// <returns>The directory, open to search it, which the caller disposes; or null.</returns>
    [SuppressMessage("Reliability", "CA2000", Justification = "Each is disposed once the next is open, or returned")]
    public static SafeFileHandle? OpenDirectory(PinnedHome home, string path, out ObservedKind below)
    {
        below = ObservedKind.Inaccessible;
        var current = Native.OpenDirectoryIn(home.Root, ".");
        if (current is null || path == HomePath.Root)
            return current;
        foreach (var name in path.Split('/'))
        {
            using var parent = current;
            current = null;
            var status = Native.StatIn(parent, name, out var missing);
            if (status is not { } found)
            {
                below = missing ? ObservedKind.Missing : ObservedKind.Inaccessible;
                return null;
            }
            if (!found.IsDirectory || found.IsSymlink || found.Device != home.Device)
            {
                below = ObservedKind.BlockedParent;
                return null;
            }
            current = OpenSame(parent, name, found);
            if (current is null)
                return null;
        }
        return current;
    }

    /// <summary>Lists the names in a home's directory open as <paramref name="directory"/>.</summary>
    /// <returns>The names, or null where they couldn't all be listed.</returns>
    public static HashSet<string>? ListNames(SafeHandle directory) =>
        Native.ListNamesIn(directory, MaxNames) is { } names ? new(names, StringComparer.Ordinal) : null;

    /// <summary>Tells whether two statuses are of the one file, of the same type.</summary>
    public static bool IsSame(FileStatus first, FileStatus second) =>
        first.Device == second.Device && first.Inode == second.Inode && first.IsDirectory == second.IsDirectory
        && first.IsSymlink == second.IsSymlink && first.IsRegularFile == second.IsRegularFile;

    /// <summary>Opens the directory <paramref name="name"/> in <paramref name="directory"/>, without following a
    /// symlink, if it's still the one <paramref name="expected"/> describes.</summary>
    [SuppressMessage("Reliability", "CA2000", Justification = "Returned to the caller, which disposes it, or disposed")]
    private static SafeFileHandle? OpenSame(SafeHandle directory, string name, FileStatus expected)
    {
        var opened = Native.OpenDirectoryIn(directory, name);
        if (opened is null)
            return null;
        if (Native.StatOpenFile(opened) is { } now && IsSame(now, expected))
            return opened;
        opened.Dispose();
        return null;
    }

    [SuppressMessage("Reliability", "CA2000", Justification = "The using block disposes it once it isn't null")]
    private static HomeLook LookAtFile(SafeHandle directory, string name, FileStatus found)
    {
        SafeFileHandle? file;
        try
        {
            file = Native.OpenProtectedIn(directory, name, write: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(ObservedEntry.Inaccessible, found, IsMountPoint: false);
        }
        using (file)
        {
            // Replaced since it was looked at: what's there now is unknown until the next look.
            if (file is null || Native.StatOpenFile(file) is not { } opened || !IsSame(opened, found))
                return new(ObservedEntry.Inaccessible, found, IsMountPoint: false);
            return HomeFiles.Fingerprint(file, HomeFiles.IsExecutable(opened)) is { } fingerprint
                ? new(ObservedEntry.OfFile(fingerprint), opened, IsMountPoint: false)
                : new(ObservedEntry.Inaccessible, opened, IsMountPoint: false);
        }
    }
}

/// <summary>What a look at one name in a home's directory found (<see cref="HomeTree.Look"/>).</summary>
/// <param name="Entry">What's there.</param>
/// <param name="Status">Its status, never through a symlink; null where nothing is there or it couldn't be looked
/// at.</param>
/// <param name="IsMountPoint">Whether it's a directory on another device than the home, which is never entered.
/// </param>
internal sealed record HomeLook(ObservedEntry Entry, FileStatus? Status, bool IsMountPoint)
{
    /// <summary>Gets what it makes each path below it, where it isn't a directory that was entered.</summary>
    public ObservedKind Below => Entry.Kind switch
    {
        ObservedKind.Missing => ObservedKind.Missing,
        ObservedKind.Inaccessible when !IsMountPoint => ObservedKind.Inaccessible,
        _ => ObservedKind.BlockedParent,
    };
}
