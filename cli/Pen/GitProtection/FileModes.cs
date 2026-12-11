using System.Diagnostics.CodeAnalysis;
using Pen.Platform;

namespace Pen.GitProtection;

/// <summary>
/// The mode changes the .git check makes to directories it must look or write in, and how it shows modes.
/// </summary>
internal static class FileModes
{
    /// <summary>
    /// Adds u+rx to the directory <paramref name="path"/>, below <paramref name="root"/>, so it can be listed, and u+w
    /// too if <paramref name="write"/>.
    /// </summary>
    /// <param name="root">A directory Pen trusts, holding <paramref name="path"/>.</param>
    /// <param name="path">The directory.</param>
    /// <param name="write">Whether to add u+w.</param>
    /// <param name="change">The change made, when the result is true.</param>
    /// <returns>
    /// Whether it changed the mode: false for a symlink or anything but a directory, a directory that already has the
    /// bits, or one it can't change (another user's).
    /// </returns>
    /// <remarks>
    /// It never changes a mode through a symlink, which an overlapping session could have swapped in since the
    /// listing, for the directory or one on the way to it, since chmod would change whatever the symlink leads to: the
    /// change is made in the directory reached from <paramref name="root"/> without following one
    /// (<see cref="Native.ChangeModeIn"/>).
    /// </remarks>
    internal static bool TryMakeListable(
        TrustedRoot root,
        string path,
        bool write,
        [NotNullWhen(true)] out ModeChange? change)
    {
        change = null;
        try
        {
            using var parent = root.OpenParentBelow(path);
            var name = Path.GetFileName(path);
            if (Native.StatIn(parent, name) is not
                { IsDirectory: true, IsSymlink: false, Permissions: { } was } status)
            {
                return false;
            }
            var added = UnixFileMode.UserRead | UnixFileMode.UserExecute;
            if (write)
                added |= UnixFileMode.UserWrite;
            var now = was | added;
            if (now == was)
                return false; // the mode isn't why it can't be listed
            Native.ChangeModeIn(parent, name, status, now);
            change = new(path, was, now);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Formats a file mode in octal, as chmod takes it.</summary>
    internal static string Octal(UnixFileMode mode) => Convert.ToString((int)mode, 8);
}
