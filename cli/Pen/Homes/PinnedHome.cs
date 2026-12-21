using System.Diagnostics.CodeAnalysis;
using Microsoft.Win32.SafeHandles;
using Pen.Platform;

namespace Pen.Homes;

/// <summary>A repo's sandbox home held open from its trusted parent, the project's runtime dir, with that dir held
/// open beside it for the home's records.</summary>
/// <remarks>
/// <para>
/// The runtime dir is the host user's alone, so it's opened as named. The home is the agent's to write: it's opened
/// from the runtime dir without following a symlink, checked to be a directory the user owns, and everything in it is
/// reached from this handle, never by path, so a directory the agent swapped for a link can't lead a change
/// elsewhere.
/// </para>
/// <para>
/// Its <see cref="Identity"/> is its device and inode, and on Linux its birth time, which tells a directory made
/// where another was removed from it. On macOS the agent can set a directory's birth time through Docker's file
/// sharing, and APFS doesn't reuse inode numbers, so there it's left out, as
/// <see cref="Sessions.PinnedDir.IsSameRoot(FileStatus)"/> does. A record compares it without the device
/// (<see cref="HomeIdentity.Names"/>), which can change across reboots.
/// </para>
/// </remarks>
internal sealed class PinnedHome : IDisposable
{
    /// <summary>The home's name in the runtime dir.</summary>
    public const string HomeName = "home";

    private PinnedHome(string runtimeDir, SafeFileHandle runtime, SafeFileHandle root, FileStatus status)
    {
        RuntimeDir = runtimeDir;
        Runtime = runtime;
        Root = root;
        Device = status.Device;
        Identity = new(status.Device, status.Inode, OperatingSystem.IsMacOS() ? null : status.BirthTime);
    }

    /// <summary>Gets the runtime dir's path, for messages.</summary>
    public string RuntimeDir { get; }

    /// <summary>Gets the home's path, for messages.</summary>
    public string Path => System.IO.Path.Combine(RuntimeDir, HomeName);

    /// <summary>Gets the runtime dir, open to search it.</summary>
    public SafeFileHandle Runtime { get; }

    /// <summary>Gets the home, open to search it.</summary>
    public SafeFileHandle Root { get; }

    /// <summary>Gets the device the home is on: a directory below it on another is a mount, never crossed.</summary>
    public ulong Device { get; }

    /// <summary>Gets which directory the home is, for its records.</summary>
    public HomeIdentity Identity { get; }

    /// <summary>Opens the home in <paramref name="runtimeDir"/>.</summary>
    /// <param name="runtimeDir">The project's runtime dir.</param>
    /// <param name="home">The home, held open, which the caller disposes.</param>
    /// <param name="problem">Why it can't be used, where it can't.</param>
    /// <returns>Whether it was opened.</returns>
    [SuppressMessage("Reliability", "CA2000", Justification = "Kept by the home returned, or disposed in finally")]
    public static bool TryOpen(
        string runtimeDir,
        [NotNullWhen(true)] out PinnedHome? home,
        out HomeRootProblem problem)
    {
        home = null;
        problem = HomeRootProblem.Unreachable;
        if (!Native.CanWalkDescriptors)
        {
            problem = HomeRootProblem.Unsupported;
            return false;
        }
        var runtime = Native.OpenDirectoryToSearch(runtimeDir);
        if (runtime is null)
            return false;
        SafeFileHandle? root = null;
        try
        {
            var status = Native.StatIn(runtime, HomeName, out var missing);
            problem = status switch
            {
                null => missing ? HomeRootProblem.Missing : HomeRootProblem.Unreachable,
                { IsSymlink: true } => HomeRootProblem.Symlink,
                { IsDirectory: false } => HomeRootProblem.NotADirectory,
                { Owner: { } owner } when owner == Native.GetUid() => HomeRootProblem.None,
                _ => HomeRootProblem.NotOwned,
            };
            if (problem != HomeRootProblem.None)
                return false;
            root = Native.OpenDirectoryIn(runtime, HomeName);
            // The directory opened is the one checked, not one put in its place since.
            if (root is null || Native.StatOpenFile(root) is not { IsDirectory: true } opened
                || opened.Device != status!.Value.Device || opened.Inode != status.Value.Inode)
            {
                problem = HomeRootProblem.Unreachable;
                return false;
            }
            home = new(runtimeDir, runtime, root, opened);
            return true;
        }
        finally
        {
            if (home is null)
            {
                root?.Dispose();
                runtime.Dispose();
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Root.Dispose();
        Runtime.Dispose();
    }
}

/// <summary>Why a repo's sandbox home can't be used (<see cref="PinnedHome.TryOpen"/>).</summary>
internal enum HomeRootProblem
{
    /// <summary>Nothing's wrong.</summary>
    None,

    /// <summary>Nothing is there.</summary>
    Missing,

    /// <summary>It's a symlink.</summary>
    Symlink,

    /// <summary>It isn't a directory.</summary>
    NotADirectory,

    /// <summary>It's another user's.</summary>
    NotOwned,

    /// <summary>It, or the runtime dir holding it, couldn't be opened or looked at.</summary>
    Unreachable,

    /// <summary>Pen can't reach it through descriptors on this platform.</summary>
    Unsupported,
}
