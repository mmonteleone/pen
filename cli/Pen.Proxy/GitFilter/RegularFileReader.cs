using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Platform;

namespace Pen.Proxy.GitFilter;

/// <summary>Reads small files whole: regular files only, never through a symlink at the name, and bounded.</summary>
/// <remarks>
/// Every file is hostile input. A FIFO would block a plain open until a writer comes, and a sparse file costs nothing
/// to make and would run the proxy out of memory; the open doesn't block, and the size check and read use that same
/// descriptor.
/// </remarks>
internal static class RegularFileReader
{
    /// <summary>The largest file read: far above any real config.</summary>
    public const int MaxLength = 1024 * 1024;

    /// <summary>Reads the regular file at <paramref name="path"/>.</summary>
    /// <returns>
    /// The bytes, or null if it's a symlink, anything but a regular file, over <see cref="MaxLength"/>, or grows past
    /// its size while read.
    /// </returns>
    /// <exception cref="FileNotFoundException">Nothing is at the path.</exception>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    /// <exception cref="IOException">Reading fails.</exception>
    public static byte[]? Read(string path)
    {
        using var handle = Native.OpenRegularNoFollow(path);
        return handle is null ? null : Read(handle, MaxLength);
    }

    /// <summary>Reads a regular file opened to read, from its start.</summary>
    /// <param name="handle">The open file.</param>
    /// <param name="maxLength">The most bytes it may hold.</param>
    /// <returns>The bytes, or null if it holds more than <paramref name="maxLength"/>, or grows past its size while
    /// read.</returns>
    /// <exception cref="IOException">Reading fails.</exception>
    public static byte[]? Read(SafeFileHandle handle, int maxLength)
    {
        var length = RandomAccess.GetLength(handle);
        if (length > maxLength)
            return null;
        var bytes = new byte[length];
        var total = 0;
        while (total < bytes.Length)
        {
            var read = Native.ReadAt(handle, bytes.AsSpan(total), total);
            if (read == 0)
                return bytes[..total];
            total += read;
        }

        // A byte past the size read means the file grew past what was checked.
        Span<byte> spare = stackalloc byte[1];
        return Native.ReadAt(handle, spare, length) == 0 ? bytes : null;
    }
}
