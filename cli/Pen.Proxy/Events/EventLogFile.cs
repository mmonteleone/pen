using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Platform;
using Pen.Shared.Control;

namespace Pen.Proxy.Events;

/// <summary>The event log's current file in its directory, which takes whole lines and is replaced by a new one on
/// rotation (<see cref="EventLogFiles"/>).</summary>
/// <remarks>
/// <para>The file is never opened through a symlink: a new one is created exclusively, which fails on anything at its
/// name, and an existing one is opened with O_NOFOLLOW and must be a regular file with no other hard link. Only the
/// owner can read it, from the moment it exists.</para>
/// <para>Each append is one positioned write at the end of what's been written. When a write fails, what it wrote
/// is cut off again where possible, so the file holds only whole lines. A file left ending in part of a line (by a
/// crash) gets a newline before anything more is written.</para>
/// <para>Not thread-safe: the event log writer is its only user.</para>
/// </remarks>
/// <param name="directory">The event log's directory.</param>
internal sealed class EventLogFile(string directory) : IDisposable
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const int MaxOpenAttempts = 3;

    private readonly string _currentPath = Path.Combine(directory, EventLogFiles.Current);
    private readonly string _previousPath = Path.Combine(directory, EventLogFiles.Previous);
    private SafeFileHandle? _handle;

    /// <summary>Gets how many bytes the current file holds.</summary>
    public long Length { get; private set; }

    /// <summary>Opens the current file, creating it if it's missing, and ends it in a whole line.</summary>
    /// <exception cref="IOException">It can't be opened or written, or isn't a regular file.</exception>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    public async ValueTask OpenAsync()
    {
        if (_handle is not null)
            return;
        var handle = OpenCurrent();
        try
        {
            var length = RandomAccess.GetLength(handle);
            if (length > 0)
            {
                var last = new byte[1];
                await RandomAccess.ReadAsync(handle, last, length - 1);
                if (last[0] != (byte)'\n')
                {
                    await RandomAccess.WriteAsync(handle, "\n"u8.ToArray(), length);
                    length++;
                }
            }
            _handle = handle;
            Length = length;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Appends <paramref name="lines"/>, whole lines, to the current file, opening it again first if a
    /// rotation left it closed.</summary>
    /// <exception cref="IOException">The write failed; the file still ends in a whole line where truncating it
    /// back succeeded.</exception>
    public async ValueTask AppendAsync(ReadOnlyMemory<byte> lines)
    {
        await OpenAsync();
        if (_handle is not { } handle)
            return;
        try
        {
            await RandomAccess.WriteAsync(handle, lines, Length);
            Length += lines.Length;
        }
        catch (IOException)
        {
            TryTruncate(handle);
            throw;
        }
    }

    /// <summary>Renames the current file to the previous one, replacing it, and starts a new current file.</summary>
    /// <exception cref="IOException">The rename or the new file failed; the next append opens the current file
    /// again, whichever it is.</exception>
    public async ValueTask RotateAsync()
    {
        Close();
        // rename(2) moves the name itself, never what a symlink there points to.
        File.Move(_currentPath, _previousPath, overwrite: true);
        await OpenAsync();
    }

    public void Dispose() => Close();

    private void Close()
    {
        _handle?.Dispose();
        _handle = null;
        Length = 0;
    }

    /// <summary>Opens the current file without following a symlink, creating it owner-only if it's missing.</summary>
    private SafeFileHandle OpenCurrent()
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return CreateCurrent();
            }
            catch (IOException) when (File.Exists(_currentPath) || IsSymlink(_currentPath))
            {
                // Something is already there: open it if it's a regular file.
            }
            try
            {
                return OpenExisting();
            }
            catch (FileNotFoundException) when (attempt < MaxOpenAttempts)
            {
                // It went away in between: create it.
            }
        }
    }

    /// <summary>Opens the file that's there, which must be a regular file with no other link: writing through a hard
    /// link, or truncating one, would change a file elsewhere.</summary>
    private SafeFileHandle OpenExisting()
    {
        var handle = Native.OpenRegularNoFollowForWriting(_currentPath)
            ?? throw new IOException($"{_currentPath} isn't a regular file");
        try
        {
            if (Native.LinkCount(handle) > 1)
                throw new IOException($"{_currentPath} has more than one hard link");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Creates the current file owner-only. O_CREAT | O_EXCL fails on anything at the name, a symlink too,
    /// so nothing is followed.</summary>
    private SafeFileHandle CreateCurrent() => Native.CreateNew(_currentPath, OwnerOnly);

    private static bool IsSymlink(string path) => new FileInfo(path).LinkTarget is not null;

    private void TryTruncate(SafeFileHandle handle)
    {
        try
        {
            RandomAccess.SetLength(handle, Length);
        }
        catch (IOException)
        {
            // The next open checks the file ends in a whole line; until then the write's own failure is reported.
            Close();
        }
    }
}
