using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Win32.SafeHandles;

namespace Pen.Proxy.GitFilter.Fuse;

/// <summary>The files a FUSE connection has open, by the handle (fh) its OPEN or CREATE reply gave the kernel.
/// </summary>
/// <remarks>
/// Handles start at 1 and are never reused in a connection; 0 is what OPENDIR gives, and names no file here. At most
/// a set number are open at once, so the kernel's opens can't grow the table without bound.
/// </remarks>
/// <param name="capacity">The most files open at once.</param>
internal sealed class FuseOpenFiles(int capacity)
{
    private readonly ConcurrentDictionary<ulong, FuseOpenFile> _open = new();
    private long _lastHandle;
    private int _count;

    /// <summary>Gets how many files are open.</summary>
    public int Count => Volatile.Read(ref _count);

    /// <summary>Records an open file.</summary>
    /// <param name="file">What was opened.</param>
    /// <param name="handle">Its handle, when the result is true.</param>
    /// <returns>False if as many files as the table holds are open already.</returns>
    public bool TryAdd(FuseOpenFile file, out ulong handle)
    {
        if (Interlocked.Increment(ref _count) > capacity)
        {
            Interlocked.Decrement(ref _count);
            handle = 0;
            return false;
        }

        handle = (ulong)Interlocked.Increment(ref _lastHandle);
        _open[handle] = file;
        return true;
    }

    /// <summary>Records what a handle <see cref="TryAdd"/> gave has open, once it's known.</summary>
    /// <param name="handle">The handle, not yet given to the kernel.</param>
    /// <param name="file">What it has open.</param>
    public void Set(ulong handle, FuseOpenFile file) => _open[handle] = file;

    /// <summary>Finds an open file by its handle.</summary>
    public bool TryGet(ulong handle, out FuseOpenFile file) => _open.TryGetValue(handle, out file);

    /// <summary>Finds a host file a read-only open holds on an ID, whichever handle holds it.</summary>
    /// <param name="id">The ID.</param>
    /// <param name="file">The open file, when the result is true.</param>
    /// <remarks>Looks through every open file, so it's for what a request on the ID alone can't otherwise answer.
    /// </remarks>
    public bool TryFindHeld(ulong id, [NotNullWhen(true)] out SafeFileHandle? file)
    {
        foreach (var (_, open) in _open)
        {
            if (open.Id == id && open.File is { } held)
            {
                file = held;
                return true;
            }
        }

        file = null;
        return false;
    }

    /// <summary>Forgets an open file (RELEASE, or an open whose reply wasn't delivered).</summary>
    /// <returns>False for a handle that isn't open: one never given, or released already.</returns>
    /// <remarks>The caller closes what the file holds.</remarks>
    public bool TryRemove(ulong handle, out FuseOpenFile file)
    {
        if (!_open.TryRemove(handle, out file))
            return false;
        Interlocked.Decrement(ref _count);
        return true;
    }

    /// <summary>Forgets every open file, as the connection ends.</summary>
    /// <returns>What was open; the caller closes what each holds.</returns>
    public IReadOnlyList<FuseOpenFile> RemoveAll()
    {
        List<FuseOpenFile> removed = [];
        foreach (var handle in _open.Keys)
        {
            if (TryRemove(handle, out var file))
                removed.Add(file);
        }
        return removed;
    }
}

/// <summary>A file a FUSE connection has open.</summary>
/// <remarks>
/// A read-only OPEN holds what it opened, as POSIX has it: a snapshot version or the host's file, read and stat'ed as
/// opened even once the path is removed or replaced (by Git's gc or maintenance while another Git reads a pack, say).
/// An open to write, and a file CREATE made, hold neither: they read and write what's at the path, by the ID, so each
/// write is checked against what it changes.
/// </remarks>
/// <param name="Id">The file's ID: the node the kernel opened.</param>
/// <param name="IsWrite">Whether it was opened to write (O_WRONLY or O_RDWR), so writes through it are served.
/// </param>
/// <param name="Snapshot">
/// The snapshot handle (<see cref="ExportFileSystem.Open"/>) a read-only open holds on the version it opened, or 0.
/// </param>
/// <param name="File">
/// The host's file a read-only open holds when no snapshot version answered for its ID
/// (<see cref="ExportFileSystem.OpenToReadAsync"/>), or null.
/// </param>
internal readonly record struct FuseOpenFile(ulong Id, bool IsWrite, ulong Snapshot, SafeFileHandle? File = null);
