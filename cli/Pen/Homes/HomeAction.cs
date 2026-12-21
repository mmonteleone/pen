using System.Text.Json.Serialization;

namespace Pen.Homes;

/// <summary>One change a refresh or reset makes in a home, with what's at the path before and after it.</summary>
/// <param name="Kind">What it does.</param>
/// <param name="Path">The home-relative path it changes.</param>
/// <param name="Before">What's at the path before it, which it runs only over.</param>
/// <param name="After">What's at the path once it's done.</param>
/// <param name="Source">The layer whose file or directory it puts there; null for a removal.</param>
/// <remarks>It names no contents: whoever applies it copies the layer's file afresh and checks it against
/// <paramref name="After"/>, so stale bytes are never put in place.</remarks>
internal sealed record HomeAction(
    HomeActionKind Kind,
    string Path,
    PathFingerprint Before,
    PathFingerprint After,
    HomeLayer? Source)
{
    // Internal, so it isn't a JSON member (HomeRecordJson).
    /// <summary>Gets the manifest's entry for <see cref="Path"/> once it's done: null where Pen no longer manages
    /// the path.</summary>
    internal ManagedEntry? EntryAfter => (Kind, Source, After.Digest) switch
    {
        (HomeActionKind.CreateDirectory, { } layer, _) => ManagedEntry.FollowingDirectory(Path, layer),
        (HomeActionKind.InstallFile or HomeActionKind.ReplaceFile, { } layer, { } digest) =>
            ManagedEntry.FollowingFile(Path, layer, new(digest, After.Executable)),
        _ => null,
    };

    /// <summary>Finds what's wrong with it, for a record Pen reads back.</summary>
    /// <returns>Why it isn't an action Pen plans, or null.</returns>
    public string? FindProblem()
    {
        if (!HomePath.IsValid(Path))
            return "an action's path isn't a home-relative path";
        if (!Enum.IsDefined(Kind) || !Before.IsValid() || !After.IsValid()
            || (Source is { } layer && !Enum.IsDefined(layer)))
        {
            return "an action has an unknown kind, fingerprint or layer";
        }
        var consistent = Kind switch
        {
            HomeActionKind.CreateDirectory =>
                Before.Kind == PathKind.Missing && After.Kind == PathKind.Directory && Source is not null,
            HomeActionKind.InstallFile =>
                Before.Kind == PathKind.Missing && After.Kind == PathKind.File && Source is not null,
            HomeActionKind.ReplaceFile =>
                IsNonDirectory(Before.Kind) && After.Kind == PathKind.File && Source is not null,
            HomeActionKind.RemoveFile =>
                IsNonDirectory(Before.Kind) && After.Kind == PathKind.Missing && Source is null,
            HomeActionKind.RemoveDirectory =>
                Before.Kind == PathKind.Directory && After.Kind == PathKind.Missing && Source is null,
            _ => false,
        };
        return consistent ? null : "an action's fingerprints don't fit what it does";
    }

    private static bool IsNonDirectory(PathKind kind) => kind is PathKind.File or PathKind.Symlink or PathKind.Special;
}

/// <summary>What a <see cref="HomeAction"/> does.</summary>
/// <remarks>
/// <see cref="CreateDirectory"/> and <see cref="InstallFile"/> run only where nothing is, so they're applied by
/// primitives that never replace what's there (an exclusive create, a <c>mkdirat</c>, a no-replace rename): on a home
/// whose file system folds names by case or Unicode normalization, the path may name a file of the home's under
/// another spelling.
/// </remarks>
[JsonConverter(typeof(HomeEnumConverter<HomeActionKind>))]
internal enum HomeActionKind
{
    /// <summary>Makes a directory where there's nothing, failing rather than replace anything.</summary>
    [JsonStringEnumMemberName("createDirectory")]
    CreateDirectory,

    /// <summary>Puts a layer's file where there's nothing, failing rather than replace anything.</summary>
    [JsonStringEnumMemberName("installFile")]
    InstallFile,

    /// <summary>Puts a layer's file in place of a file, symlink or special file by rename, never writing through
    /// what's there.</summary>
    [JsonStringEnumMemberName("replaceFile")]
    ReplaceFile,

    /// <summary>Removes a file, symlink or special file, never following it.</summary>
    [JsonStringEnumMemberName("removeFile")]
    RemoveFile,

    /// <summary>Removes an empty directory, never anything in it.</summary>
    [JsonStringEnumMemberName("removeDirectory")]
    RemoveDirectory,
}
