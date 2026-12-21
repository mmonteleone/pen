using System.Text.Json.Serialization;

namespace Pen.Homes;

/// <summary>A path Pen manages in a repo's sandbox home, as its manifest records it.</summary>
/// <param name="Path">The home-relative path.</param>
/// <param name="Kind">What its source supplied: a file or a directory.</param>
/// <param name="Layer">The layer it followed last, or that won when it became local.</param>
/// <param name="State">Whether it follows its sources, or the home has overridden or deleted it.</param>
/// <param name="Digest">For a file, the <see cref="FileFingerprint.Digest"/> Pen last installed or adopted; null for
/// a directory, and for a file that was local from the start.</param>
/// <param name="Executable">For a file with <paramref name="Digest"/>, the owner executable bit with it; otherwise
/// false.</param>
/// <remarks>A directory that's <see cref="ManagedState.Local"/> or <see cref="ManagedState.Deleted"/> masks its
/// subtree, as does a file that is: nothing below it is installed, updated or withdrawn until it's reset.</remarks>
internal sealed record ManagedEntry(
    string Path,
    ManagedKind Kind,
    HomeLayer Layer,
    ManagedState State,
    string? Digest,
    bool Executable)
{
    // Internal, so it isn't a JSON member (HomeRecordJson).
    /// <summary>Gets what Pen last installed or adopted at a file, or null.</summary>
    internal FileFingerprint? Installed => Digest is null ? null : new(Digest, Executable);

    // Internal, so it isn't a JSON member (HomeRecordJson).
    /// <summary>Gets whether the home has overridden or deleted it, which masks its subtree.</summary>
    internal bool IsOverride => State != ManagedState.Following;

    /// <summary>Gets an entry for a file that follows <paramref name="layer"/>'s <paramref name="file"/>.</summary>
    public static ManagedEntry FollowingFile(string path, HomeLayer layer, FileFingerprint file) =>
        new(path, ManagedKind.File, layer, ManagedState.Following, file.Digest, file.Executable);

    /// <summary>Gets an entry for a directory that follows <paramref name="layer"/>.</summary>
    public static ManagedEntry FollowingDirectory(string path, HomeLayer layer) =>
        new(path, ManagedKind.Directory, layer, ManagedState.Following, null, false);

    /// <summary>Gets an entry for a path the home had its own version of when it was first met.</summary>
    public static ManagedEntry LocalFromTheStart(string path, ManagedKind kind, HomeLayer layer) =>
        new(path, kind, layer, ManagedState.Local, null, false);

    /// <summary>Finds what's wrong with it, for a record Pen reads back.</summary>
    /// <returns>Why it isn't an entry Pen writes, or null.</returns>
    public string? FindProblem()
    {
        if (!HomePath.IsValid(Path))
            return "an entry's path isn't a home-relative path";
        if (!Enum.IsDefined(Kind) || !Enum.IsDefined(Layer) || !Enum.IsDefined(State))
            return "an entry has an unknown kind, layer or state";
        if (Kind == ManagedKind.Directory)
            return Digest is null && !Executable ? null : "a directory's entry has a file's fingerprint";
        if (Digest is null)
        {
            if (State == ManagedState.Following)
                return "a followed file's entry has no fingerprint";
            return Executable ? "a file's entry has an executable bit without a fingerprint" : null;
        }
        return FileFingerprint.IsValidDigest(Digest) ? null : "a file's entry has a damaged fingerprint";
    }
}

/// <summary>What a managed path's source supplied (<see cref="ManagedEntry"/>).</summary>
[JsonConverter(typeof(HomeEnumConverter<ManagedKind>))]
internal enum ManagedKind
{
    /// <summary>A regular file.</summary>
    [JsonStringEnumMemberName("file")]
    File,

    /// <summary>A directory, merged with the home's by child name.</summary>
    [JsonStringEnumMemberName("directory")]
    Directory,
}

/// <summary>How a managed path stands (<see cref="ManagedEntry"/>).</summary>
[JsonConverter(typeof(HomeEnumConverter<ManagedState>))]
internal enum ManagedState
{
    /// <summary>It follows the highest layer that supplies it.</summary>
    [JsonStringEnumMemberName("following")]
    Following,

    /// <summary>The home has its own version, kept until reset: a changed file, or something other than what the
    /// source supplies.</summary>
    [JsonStringEnumMemberName("local")]
    Local,

    /// <summary>The home deleted it, which is remembered until reset, even if it's made again.</summary>
    [JsonStringEnumMemberName("deleted")]
    Deleted,
}
