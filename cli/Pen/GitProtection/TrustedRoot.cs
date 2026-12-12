using Microsoft.Win32.SafeHandles;
using Pen.Platform;
using System.Runtime.InteropServices;

namespace Pen.GitProtection;

/// <summary>
/// A directory the .git check trusts, which what it renames, removes or makes listable below it is reached from without
/// following a symlink (<see cref="Native.OpenParentBelow"/>).
/// </summary>
/// <remarks>
/// One a session pinned at its start is held open once it's found to be still that directory (<see cref="Held"/>):
/// another session's agent can move a directory inside its own project and put a symlink in its place, and every
/// change made from the held directory still lands in it, wherever its path leads, however late the swap. One that
/// isn't that directory any more refuses every change (<see cref="Refused"/>). Any other is opened as named at each
/// use.
/// </remarks>
internal sealed class TrustedRoot
{
    /// <summary>The directory held open, or null to open <see cref="Path"/> as named at each use.</summary>
    /// <remarks>Its owner disposes it once the check is done with every root.</remarks>
    private readonly SafeHandle? _handle;

    private TrustedRoot(string path, SafeHandle? handle, bool refused)
    {
        Path = path;
        _handle = handle;
        IsRefused = refused;
    }

    /// <summary>Gets the directory's path, which what's below it is named by.</summary>
    public string Path { get; }

    /// <summary>Gets whether every change below it is refused (<see cref="Refused"/>).</summary>
    public bool IsRefused { get; }

    /// <summary>Makes a root that's opened as named at each use.</summary>
    public static TrustedRoot AsNamed(string path) => new(path, null, refused: false);

    /// <summary>
    /// Makes a root for the directory <paramref name="handle"/> holds open
    /// (<see cref="Native.OpenDirectoryToSearch"/>), which the caller found to be the one it trusts and disposes once
    /// it's done with the root.
    /// </summary>
    public static TrustedRoot Held(string path, SafeHandle handle) => new(path, handle, refused: false);

    /// <summary>
    /// Makes a root for a pinned directory that isn't there as it was, which refuses every change below it, so none is
    /// made by a path that may lead somewhere else.
    /// </summary>
    public static TrustedRoot Refused(string path) => new(path, null, refused: true);

    /// <summary>Opens the directory that holds <paramref name="path"/>, below this root, through no symlink.</summary>
    /// <returns>The directory's handle, which the caller disposes.</returns>
    /// <exception cref="UnauthorizedAccessException">Permission is denied, naming the directory.</exception>
    /// <exception cref="IOException">
    /// Anything else stopped it (<see cref="Native.OpenParentBelow"/>), or the root is refused.
    /// </exception>
    public SafeFileHandle OpenParentBelow(string path) =>
        IsRefused ? throw Replaced() : Native.OpenParentBelow(_handle, Path, path);

    /// <summary>Removes the symlink at <paramref name="path"/>, below this root (<see cref="Native.RemoveSymlink"/>).
    /// </summary>
    /// <returns>What the symlink held, as its exact bytes.</returns>
    public byte[] RemoveSymlink(string path) =>
        IsRefused ? throw Replaced() : Native.RemoveSymlink(_handle, Path, path);

    /// <summary>The exception for a change below a refused root.</summary>
    private IOException Replaced() =>
        new($"{Path} isn't the directory the session started with any more, so pen changes nothing in it");
}
