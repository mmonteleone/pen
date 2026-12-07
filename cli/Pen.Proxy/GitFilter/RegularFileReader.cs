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
        if (handle is null)
            return null;
        var length = RandomAccess.GetLength(handle);
        if (length > MaxLength)
            return null;
        // One spare byte: filling it means the file grew past what was checked.
        var bytes = new byte[length + 1];
        var total = 0;
        while (total < bytes.Length)
        {
            var read = RandomAccess.Read(handle, bytes.AsSpan(total), total);
            if (read == 0)
                break;
            total += read;
        }
        return total > length ? null : bytes[..total];
    }
}
