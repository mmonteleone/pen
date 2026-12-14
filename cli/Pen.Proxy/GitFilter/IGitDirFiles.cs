using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Platform;

namespace Pen.Proxy.GitFilter;

/// <summary>
/// The git filter's reads of the small files in a git dir that it decides on by content: the files snapshots serve,
/// configs, and the indexes and content-ruled files a rename puts in place.
/// </summary>
/// <remarks>
/// Every file is hostile input. Reads never follow a symlink at the name, never wait on a FIFO, and stop at a limit,
/// as a sparse file costs nothing to make. Tests replace it with scripted reads.
/// </remarks>
internal interface IGitDirFiles
{
    /// <summary>Reads the regular file at a path whole, with its stat from the same descriptor.</summary>
    /// <param name="path">The file's path, absolute.</param>
    /// <param name="maxLength">The most bytes it may hold.</param>
    /// <param name="admit">
    /// Asked with the file's size, once it's known to be within <paramref name="maxLength"/> and before anything is
    /// allocated for its bytes; false ends the read with <see cref="GitDirFileStatus.NotAdmitted"/>. A file that then
    /// grows past that size ends it with <see cref="GitDirFileStatus.Changed"/>. Null admits every size.
    /// </param>
    public GitDirFileRead Read(string path, int maxLength, Func<long, bool>? admit = null);

    /// <summary>Reads an open regular file whole, from its start.</summary>
    /// <param name="file">The file, opened to read.</param>
    /// <param name="maxLength">The most bytes it may hold.</param>
    /// <returns>The bytes, or null if it holds more than <paramref name="maxLength"/> or grows while read.</returns>
    /// <exception cref="IOException">Reading fails.</exception>
    public byte[]? Read(SafeFileHandle file, int maxLength);

    /// <summary>Stats what is at a path without reading it or following a symlink there.</summary>
    /// <returns>False if nothing is there or it can't be stat'ed.</returns>
    public bool TryStat(string path, out FileStat stat);

    /// <summary>Tells where the files under a path live, from its file system's type.</summary>
    /// <returns><see cref="FileSystemKind.Unknown"/> if that can't be told.</returns>
    public FileSystemKind KindOf(string path);

    /// <summary>Finds the submodules' git dirs in a git dir.</summary>
    /// <param name="gitDir">The git dir, absolute.</param>
    /// <returns>Each one's path relative to <paramref name="gitDir"/>, with '/' between names, in no order.</returns>
    /// <remarks>
    /// A submodule's git dir is a directory under modules/ holding HEAD and objects/, its name may hold '/', and its
    /// own submodules' git dirs are under its modules/; a linked worktree's submodules' git dirs are under its entry's
    /// modules/ (worktrees/&lt;name&gt;/modules/). Like Git, it looks for none elsewhere inside one. It doesn't walk
    /// into symlinked directories, and skips one it can't read.
    /// </remarks>
    public IReadOnlyList<string> FindSubmoduleGitDirs(string gitDir);
}
