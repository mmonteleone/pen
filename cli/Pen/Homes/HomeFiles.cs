using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using Pen.Platform;

namespace Pen.Homes;

/// <summary>Reads, fingerprints and copies the regular files of a home, its layers and its records, through
/// descriptors already open, in bounded reads.</summary>
internal static class HomeFiles
{
    /// <summary>The largest file Pen fingerprints or installs: no layer supplies a larger one, since staging stops at
    /// that much in all, so a larger file in the home can't match anything Pen compares it with.</summary>
    public const long MaxFileBytes = 256L * 1024 * 1024;

    private const int BufferSize = 64 * 1024;

    /// <summary>Tells whether a file's owner may execute it, from its status.</summary>
    public static bool IsExecutable(FileStatus status) =>
        status.Permissions is { } mode && (mode & UnixFileMode.UserExecute) != 0;

    /// <summary>Gets the mode Pen gives a file it installs: 755 with the owner executable bit, else 644, and never a
    /// set-user-ID, set-group-ID or sticky bit.</summary>
    public static UnixFileMode GetInstalledMode(bool executable) => executable
        ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead
            | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute
        : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    /// <summary>Fingerprints the regular file open as <paramref name="file"/>.</summary>
    /// <param name="file">The file, open for reading.</param>
    /// <param name="executable">Its owner executable bit.</param>
    /// <returns>Its fingerprint, or null where it holds more than <see cref="MaxFileBytes"/> or can't be read.
    /// </returns>
    public static FileFingerprint? Fingerprint(SafeFileHandle file, bool executable) =>
        Hash(file, null, executable);

    /// <summary>Copies the regular file open as <paramref name="from"/> into <paramref name="to"/>, fingerprinting
    /// what it copies.</summary>
    /// <param name="from">The file, open for reading.</param>
    /// <param name="to">An empty file, open for writing.</param>
    /// <param name="executable">The owner executable bit of <paramref name="from"/>.</param>
    /// <returns>The fingerprint of what was copied, or null where it's more than <see cref="MaxFileBytes"/> or can't
    /// be read.</returns>
    /// <exception cref="IOException">Writing failed (a full disk, say).</exception>
    public static FileFingerprint? Copy(SafeFileHandle from, SafeFileHandle to, bool executable) =>
        Hash(from, to, executable);

    /// <summary>Reads the file open as <paramref name="file"/>, up to one byte past <paramref name="maxBytes"/>, so a
    /// file over it is told apart without reading it all.</summary>
    /// <exception cref="IOException">Reading failed.</exception>
    public static byte[] ReadBounded(SafeFileHandle file, int maxBytes)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[BufferSize];
        long total = 0;
        while (total <= maxBytes)
        {
            var read = RandomAccess.Read(file, chunk, total);
            if (read == 0)
                break;
            buffer.Write(chunk, 0, read);
            total += read;
        }
        return buffer.ToArray();
    }

    private static FileFingerprint? Hash(SafeFileHandle from, SafeFileHandle? to, bool executable)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var chunk = new byte[BufferSize];
        long total = 0;
        while (true)
        {
            int read;
            try
            {
                read = RandomAccess.Read(from, chunk, total);
            }
            catch (IOException)
            {
                return null;
            }
            if (read == 0)
                break;
            if (total + read > MaxFileBytes)
                return null;
            hash.AppendData(chunk, 0, read);
            if (to is not null)
                RandomAccess.Write(to, chunk.AsSpan(0, read), total);
            total += read;
        }
        return new(Convert.ToHexStringLower(hash.GetHashAndReset()), executable);
    }
}
