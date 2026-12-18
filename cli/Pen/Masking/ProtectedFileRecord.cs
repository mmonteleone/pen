using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Pen.Platform;

namespace Pen.Masking;

/// <summary>A file protect names, as a session found it at its start, for its end to compare.</summary>
/// <param name="RelativePath">
/// Its path in the project, /-separated, in the case it has on disk as far as it existed. Pass it through
/// <see cref="Out.Field"/> before printing it.
/// </param>
/// <param name="AtStart">What it was, or null where it didn't exist.</param>
internal sealed record ProtectedFileRecord(string RelativePath, ProtectedFileState? AtStart);

/// <summary>Which file a protected file was, and what it held.</summary>
/// <param name="Device">Its device.</param>
/// <param name="Inode">Its inode number on that device.</param>
/// <param name="BirthTime">
/// Its birth time, in nanoseconds since the Unix epoch, or null where the file system gives none.
/// </param>
/// <param name="Content">
/// What it held: "sha256:" and its SHA-256 in lower-case hex; or, for a file over <see cref="LargeFile"/> bytes,
/// "size:", its size, ":" and its modification time in nanoseconds since the Unix epoch. Never holds a space.
/// </param>
internal sealed record ProtectedFileState(ulong Device, ulong Inode, long? BirthTime, string Content)
{
    /// <summary>
    /// The largest file whose bytes are hashed; a larger one is known by its size and modification time.
    /// </summary>
    public const long LargeFile = 16 * 1024 * 1024;

    /// <summary>Reads which file <paramref name="handle"/>, open on a regular file, is, and what it holds.</summary>
    /// <exception cref="IOException">It can't be stat'ed or read.</exception>
    /// <remarks>
    /// Everything comes from the one descriptor, so a file renamed or swapped meanwhile changes nothing.
    /// </remarks>
    public static ProtectedFileState Read(SafeFileHandle handle)
    {
        var status = Native.StatOpenFile(handle) ?? throw new IOException("it can't be stat'ed");
        var length = RandomAccess.GetLength(handle);
        string content;
        if (length > LargeFile)
        {
            var modified = File.GetLastWriteTimeUtc(handle) - DateTime.UnixEpoch;
            content = string.Create(CultureInfo.InvariantCulture, $"size:{length}:{modified.Ticks * 100}");
        }
        else
        {
            content = "sha256:" + Convert.ToHexStringLower(Hash(handle, length));
        }
        return new(status.Device, status.Inode, status.BirthTime, content);
    }

    /// <summary>
    /// Hashes the first <paramref name="length"/> bytes of the open file, or all of it if it's shorter.
    /// </summary>
    private static byte[] Hash(SafeFileHandle handle, long length)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long offset = 0;
        while (offset < length)
        {
            var read = RandomAccess.Read(handle, buffer.AsSpan(0, (int)Math.Min(buffer.Length, length - offset)),
                offset);
            if (read == 0)
                break;
            hash.AppendData(buffer, 0, read);
            offset += read;
        }
        return hash.GetHashAndReset();
    }
}
