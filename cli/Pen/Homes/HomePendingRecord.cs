using System.Text.Json;

namespace Pen.Homes;

/// <summary>The changes a refresh or reset is about to make in a home and its manifest, saved before it makes any,
/// so an interrupted one can be told from a committed one, and what it did committed.</summary>
/// <param name="Version">The format's version, <see cref="CurrentVersion"/>.</param>
/// <param name="BaseGeneration">The <see cref="HomeManifest.Generation"/> of the manifest the changes apply to: a
/// manifest past it has committed them.</param>
/// <param name="Home">The home they apply to.</param>
/// <param name="Updates">The manifest's changes that need no action, one per path, in ordinal order: they stand
/// whichever actions were done.</param>
/// <param name="Actions">The changes to the home, in the order they're made.</param>
/// <remarks>Of a path's actions, the last whose <see cref="HomeAction.After"/> the path holds was done, with each
/// before it; where the path holds the first one's <see cref="HomeAction.Before"/>, none was; anything else there is
/// the home's own. A path whose directory is there but isn't a directory (one the record makes, not made yet) holds
/// none of them, nor does a path whose name its directory lists only under another spelling, by case or Unicode
/// normalization, which may be the home's own file; a path whose directory is gone holds nothing. It holds no
/// contents, so recovery never puts its bytes in place.</remarks>
internal sealed record HomePendingRecord(
    int Version,
    long BaseGeneration,
    HomeIdentity Home,
    IReadOnlyList<ManagedEntryUpdate> Updates,
    IReadOnlyList<HomeAction> Actions)
{
    /// <summary>The version Pen writes and reads.</summary>
    public const int CurrentVersion = 1;

    /// <summary>The most actions a record holds: no path takes more than two.</summary>
    public const int MaxActions = 2 * HomeManifest.MaxEntries;

    /// <summary>The most bytes Pen reads or writes for a record.</summary>
    public const int MaxBytes = 2 * HomeManifest.MaxBytes;

    /// <summary>Gets the record of what <paramref name="plan"/> is about to do.</summary>
    public static HomePendingRecord For(HomePlan plan) =>
        new(CurrentVersion, plan.Base.Generation, plan.Base.Home, plan.Updates, plan.Actions);

    /// <summary>Tells whether it's about <paramref name="manifest"/>: the home and generation it names. A manifest
    /// of the same home past that generation has committed it.</summary>
    public bool AppliesTo(HomeManifest manifest) =>
        manifest.Generation == BaseGeneration && manifest.Home == Home;

    /// <summary>Composes the manifest an interrupted refresh or reset leaves: <paramref name="base"/>, then its
    /// updates, then the entry each completed action leaves.</summary>
    /// <param name="base">The manifest it applies to (<see cref="AppliesTo"/>).</param>
    /// <param name="completed">Whether an action was done.</param>
    /// <returns>The manifest, a generation past <paramref name="base"/>.</returns>
    /// <exception cref="ArgumentException">It doesn't apply to <paramref name="base"/>.</exception>
    public HomeManifest ComposeManifest(HomeManifest @base, Func<HomeAction, bool> completed) =>
        AppliesTo(@base)
            ? @base.Compose(Updates, Actions.Where(completed))
            : throw new ArgumentException("the record isn't about this manifest", nameof(@base));

    /// <summary>Reads a record <see cref="Format"/> wrote.</summary>
    /// <exception cref="FormatException">It's too large, from another version of Pen, or not a record Pen writes:
    /// the message says which, without naming a path.</exception>
    public static HomePendingRecord Parse(ReadOnlySpan<byte> json) =>
        HomeRecordJson.Read<HomePendingRecord>(json, MaxBytes, CurrentVersion, record => record.FindProblem());

    /// <summary>Writes the record as JSON.</summary>
    /// <exception cref="FormatException">It's one <see cref="Parse"/> would refuse, so it isn't written.</exception>
    public byte[] Format()
    {
        if (FindProblem() is { } problem)
            throw new FormatException(problem);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, HomeRecordJson.Default.HomePendingRecord);
        return bytes.Length <= MaxBytes ? bytes : throw new FormatException("it's larger than Pen reads");
    }

    /// <summary>Finds what's wrong with it.</summary>
    /// <returns>Why it isn't a record Pen writes, or null.</returns>
    private string? FindProblem()
    {
        if (Version != CurrentVersion)
            return "it was written by another version of Pen";
        if (BaseGeneration < 0)
            return "its generation is negative";
        // The manifest it commits is a generation past it.
        if (BaseGeneration == long.MaxValue)
            return "its generation can't go any higher";
        // Never applied to any home but the one it names.
        if (Home is null)
            return "it names no home";
        if (Updates.Count > HomeManifest.MaxEntries || Actions.Count > MaxActions)
            return "it has more updates or actions than Pen writes";
        string? previous = null;
        foreach (var update in Updates)
        {
            // The serializer doesn't hold a list's elements to their annotations.
            if (update is null)
                return "it has an empty update";
            if (!HomePath.IsValid(update.Path) || update.Entry?.FindProblem() is not null
                || (update.Entry is { } entry && entry.Path != update.Path))
            {
                return "an update's path or entry isn't one Pen writes";
            }
            if (previous is not null && string.CompareOrdinal(previous, update.Path) >= 0)
                return "its updates aren't one per path in order";
            previous = update.Path;
        }
        // Each path's actions follow on from one another: each starts from what the one before left there.
        Dictionary<string, PathFingerprint> last = new(StringComparer.Ordinal);
        foreach (var action in Actions)
        {
            // The serializer doesn't hold a list's elements to their annotations.
            if (action is null)
                return "it has an empty action";
            if (action.FindProblem() is { } problem)
                return problem;
            if (last.TryGetValue(action.Path, out var before) && before != action.Before)
                return "a path's actions don't follow on from one another";
            last[action.Path] = action.After;
        }
        return null;
    }
}
