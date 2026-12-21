using System.Text.Json.Serialization;

namespace Pen.Homes;

/// <summary>What is at a home path before or after a planned action (<see cref="HomeAction"/>), as far as Pen
/// compares it.</summary>
/// <param name="Kind">What's there.</param>
/// <param name="Digest">A regular file's <see cref="FileFingerprint.Digest"/>; null for anything else.</param>
/// <param name="Executable">A regular file's owner executable bit; false for anything else.</param>
internal sealed record PathFingerprint(PathKind Kind, string? Digest, bool Executable)
{
    /// <summary>Gets the fingerprint of nothing at the path.</summary>
    public static PathFingerprint Missing { get; } = new(PathKind.Missing, null, false);

    /// <summary>Gets the fingerprint of a directory.</summary>
    public static PathFingerprint Directory { get; } = new(PathKind.Directory, null, false);

    /// <summary>Gets the fingerprint of a symlink, whatever its target.</summary>
    public static PathFingerprint Symlink { get; } = new(PathKind.Symlink, null, false);

    /// <summary>Gets the fingerprint of a FIFO, socket or device.</summary>
    public static PathFingerprint Special { get; } = new(PathKind.Special, null, false);

    /// <summary>Gets the fingerprint of a regular file.</summary>
    public static PathFingerprint Of(FileFingerprint file) => new(PathKind.File, file.Digest, file.Executable);

    /// <summary>Tells whether it's well formed: a known kind, with a digest exactly where it's a regular file.
    /// </summary>
    public bool IsValid() => Enum.IsDefined(Kind)
        && (Kind == PathKind.File ? FileFingerprint.IsValidDigest(Digest) : Digest is null && !Executable);
}

/// <summary>What kind of thing is at a home path (<see cref="PathFingerprint"/>).</summary>
[JsonConverter(typeof(HomeEnumConverter<PathKind>))]
internal enum PathKind
{
    /// <summary>Nothing.</summary>
    [JsonStringEnumMemberName("missing")]
    Missing,

    /// <summary>A regular file.</summary>
    [JsonStringEnumMemberName("file")]
    File,

    /// <summary>A directory.</summary>
    [JsonStringEnumMemberName("directory")]
    Directory,

    /// <summary>A symlink.</summary>
    [JsonStringEnumMemberName("symlink")]
    Symlink,

    /// <summary>A FIFO, socket or device.</summary>
    [JsonStringEnumMemberName("special")]
    Special,
}
