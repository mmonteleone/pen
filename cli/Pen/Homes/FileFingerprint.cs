using System.Security.Cryptography;

namespace Pen.Homes;

/// <summary>What Pen compares of a regular file in a home or its sources: its bytes, by SHA-256, and whether its
/// owner may execute it.</summary>
/// <param name="Digest">The SHA-256 of its bytes, in lowercase hex.</param>
/// <param name="Executable">Whether its owner executable bit is set.</param>
/// <remarks>Timestamps, inode changes and every other mode bit are left out, so a save of the same bytes by rename
/// is the same file.</remarks>
internal sealed record FileFingerprint(string Digest, bool Executable)
{
    /// <summary>Fingerprints <paramref name="content"/>.</summary>
    public static FileFingerprint Of(ReadOnlySpan<byte> content, bool executable) =>
        new(Convert.ToHexStringLower(SHA256.HashData(content)), executable);

    /// <summary>Tells whether <paramref name="digest"/> is a SHA-256 in lowercase hex.</summary>
    public static bool IsValidDigest(string? digest) =>
        digest is { Length: 64 } && digest.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');
}
