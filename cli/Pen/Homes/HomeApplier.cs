using Microsoft.Win32.SafeHandles;
using Pen.Platform;

namespace Pen.Homes;

/// <summary>Makes a plan's changes in a pinned home, in order, each only over what the plan found there.</summary>
/// <remarks>
/// <para>
/// Each action's path is looked at again just before it's changed, through descriptors from the home down, and
/// changed only while it holds the action's <see cref="HomeAction.Before"/>: a file by its bytes and owner executable
/// bit, anything else by its kind. Nothing is written through a file that's there: a file is written whole into a
/// new private file in the same directory (mode 600 until it's complete, then 644 or 755, never a set-user-ID,
/// set-group-ID or sticky bit, and never another owner), synced, and renamed into place, with a no-replace rename
/// where nothing is to be there and a replacing one only over what was looked at, checked to be the same file just
/// before. Directories are made with mkdirat, which never replaces anything, and removed only when empty.
/// </para>
/// <para>
/// The directories it changes aren't synced: until the caller syncs each that holds an action made, a crash can
/// still lose that action's rename, mkdirat or unlinkat.
/// </para>
/// <para>
/// A layer's file is read again to install it, and installed only where what's read has the fingerprint planned. An
/// action that can't be made is skipped, with every later one at or below its path, and warned of; the rest go on.
/// </para>
/// </remarks>
/// <param name="home">The home.</param>
/// <param name="layers">The layers the plan was made from, whose files it installs.</param>
internal sealed class HomeApplier(PinnedHome home, IReadOnlyList<StagedLayer> layers)
{
    /// <summary>The start of the name a file is written under before it's renamed into place: one a Pen that was
    /// killed meanwhile leaves is an untracked file of the home's.</summary>
    private const string TemporaryPrefix = ".pen-home-new.";

    /// <summary>The mode Pen makes a directory with, narrowed by the umask: 755.</summary>
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
        | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead
        | UnixFileMode.OtherExecute;

    /// <summary>Gets what's called with each action once its path is found to hold the action's
    /// <see cref="HomeAction.Before"/>, just before it's made: for tests that change the home then.</summary>
    internal Action<HomeAction>? Looked { get; init; }

    /// <summary>Makes <paramref name="actions"/>, in order.</summary>
    /// <returns>The actions made, and a warning for each that couldn't be.</returns>
    public HomeApplyResult Apply(IEnumerable<HomeAction> actions)
    {
        HashSet<HomeAction> done = [];
        List<string> failed = [];
        List<HomeWarning> warnings = [];
        foreach (var action in actions)
        {
            if (failed.Exists(path => action.Path == path
                    || action.Path.StartsWith(path + "/", StringComparison.Ordinal)))
            {
                continue;
            }
            if (TryApply(action) is { } warning)
            {
                failed.Add(action.Path);
                warnings.Add(warning);
            }
            else
            {
                done.Add(action);
            }
        }
        return new(done, warnings);
    }

    /// <summary>Makes one action.</summary>
    /// <returns>Why it couldn't be made, or null once it's made.</returns>
    private HomeWarning? TryApply(HomeAction action)
    {
        using var directory = HomeTree.OpenDirectory(home, HomePath.GetParent(action.Path), out var below);
        if (directory is null)
            return Failed(action, below);
        // The caller syncs the directory once the action is made, which takes reading it: one that can't be read is
        // skipped, as one that can't be written is, rather than changed and left unsynced.
        using (var readable = Native.ReopenDirectoryToRead(directory))
        {
            if (readable is null)
                return Failed(action, ObservedKind.Inaccessible);
        }
        var name = HomePath.GetName(action.Path);
        var look = HomeTree.Look(home, directory, name, listNames: false, out var entered);
        entered?.Dispose();
        if (look.Entry.Kind is ObservedKind.Inaccessible or ObservedKind.BlockedParent
            || look.Entry.ToFingerprint() != action.Before)
        {
            return Failed(action, look.Entry.Kind);
        }
        Looked?.Invoke(action);
        try
        {
            return action.Kind switch
            {
                HomeActionKind.CreateDirectory => Native.MakeDirectoryIn(directory, name, DirectoryMode)
                    ? null
                    : Failed(action, null),
                HomeActionKind.InstallFile or HomeActionKind.ReplaceFile => Install(directory, name, action, look),
                HomeActionKind.RemoveFile => Remove(directory, name, action, look, isDirectory: false),
                HomeActionKind.RemoveDirectory => Remove(directory, name, action, look, isDirectory: true),
                _ => Failed(action, null),
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Failed(action, null);
        }
    }

    private HomeWarning? Install(SafeFileHandle directory, string name, HomeAction action, HomeLook look)
    {
        var layer = layers.FirstOrDefault(candidate => candidate.Layer == action.Source);
        using var source = layer?.OpenFile(action.Path);
        if (source is null)
            return SourceWarning(action, SourceProblem.Unreadable);
        var placed = false;
        using (var temporary = Native.CreateTemporaryIn(directory, TemporaryPrefix, out var temporaryName))
        {
            try
            {
                var copied = HomeFiles.Copy(source.Handle, temporary, source.Executable);
                if (copied is null || PathFingerprint.Of(copied) != action.After)
                    return SourceWarning(action, SourceProblem.ChangedDuringCopy);
                File.SetUnixFileMode(temporary, HomeFiles.GetInstalledMode(copied.Executable));
                Native.Sync(temporary);
                if (action.Kind == HomeActionKind.InstallFile)
                {
                    placed = Native.TryRenameNoReplaceIn(directory, temporaryName, name);
                }
                else if (IsStill(directory, name, look))
                {
                    Native.RenameIn(directory, temporaryName, name);
                    placed = true;
                }
            }
            finally
            {
                if (!placed)
                    RemoveQuietly(directory, temporaryName);
            }
        }
        return placed ? null : Failed(action, null);
    }

    private static HomeWarning? Remove(
        SafeFileHandle directory,
        string name,
        HomeAction action,
        HomeLook look,
        bool isDirectory)
    {
        if (!IsStill(directory, name, look))
            return Failed(action, null);
        Native.RemoveIn(directory, name, isDirectory);
        return null;
    }

    /// <summary>Tells whether <paramref name="name"/> is still what <paramref name="look"/> found there: the same file,
    /// of the same size, unchanged since (its modification and status change times).</summary>
    /// <remarks>A write in place shows as a later time, but not one within the file system's clock tick of the look,
    /// which on Linux can be a few milliseconds.</remarks>
    private static bool IsStill(SafeFileHandle directory, string name, HomeLook look) =>
        look.Status is { } then && Native.StatIn(directory, name) is { } now && HomeTree.IsSame(now, then)
        && now.Size == then.Size && now.ModifiedTime == then.ModifiedTime && now.ChangedTime == then.ChangedTime;

    private static void RemoveQuietly(SafeFileHandle directory, string name)
    {
        try
        {
            Native.RemoveIn(directory, name, isDirectory: false);
        }
        catch (IOException)
        {
            // Left as an untracked file of the home's.
        }
    }

    private static HomeWarning Failed(HomeAction action, ObservedKind? found) =>
        new(HomeWarningKind.ChangeFailed, action.Path) { Found = found };

    private static HomeWarning SourceWarning(HomeAction action, SourceProblem problem) =>
        new(HomeWarningKind.SourceUnknown, action.Path) { Layer = action.Source, Problem = problem };
}

/// <summary>What making a plan's changes did (<see cref="HomeApplier.Apply"/>).</summary>
/// <param name="Done">The actions made.</param>
/// <param name="Warnings">A warning for each action that couldn't be made; those after it at or below its path were
/// skipped without one.</param>
internal sealed record HomeApplyResult(IReadOnlySet<HomeAction> Done, IReadOnlyList<HomeWarning> Warnings);
