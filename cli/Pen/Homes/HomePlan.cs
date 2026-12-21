using System.Text.Json;

namespace Pen.Homes;

/// <summary>What a refresh or reset of a home is to do: its actions, in order, the manifest's other changes, and
/// what it left as it was.</summary>
/// <param name="base">The manifest it starts from.</param>
/// <param name="updates">The manifest's changes that need no action, one per path, in ordinal order.</param>
/// <param name="actions">The changes to the home, in the order they're made: a directory is made before anything in
/// it, and removed after.</param>
/// <param name="warnings">What it left as it was, and why.</param>
/// <remarks>An action must not run once an earlier one at its path, or at a directory above it, has failed.</remarks>
internal sealed class HomePlan(
    HomeManifest @base,
    IReadOnlyList<ManagedEntryUpdate> updates,
    IReadOnlyList<HomeAction> actions,
    IReadOnlyList<HomeWarning> warnings)
{
    /// <summary>Gets the manifest it starts from.</summary>
    public HomeManifest Base { get; } = @base;

    /// <summary>Gets the manifest's changes that need no action.</summary>
    public IReadOnlyList<ManagedEntryUpdate> Updates { get; } = updates;

    /// <summary>Gets the changes to the home, in order.</summary>
    public IReadOnlyList<HomeAction> Actions { get; } = actions;

    /// <summary>Gets what it left as it was.</summary>
    public IReadOnlyList<HomeWarning> Warnings { get; } = warnings;

    /// <summary>Gets the manifest once every action is done.</summary>
    public HomeManifest Manifest => ComposeManifest(_ => true);

    /// <summary>Gets whether it changes the home or its manifest at all.</summary>
    public bool ChangesAnything => Updates.Count > 0 || Actions.Count > 0;

    /// <summary>Composes the manifest from what was actually done: its updates, and the entry each completed action
    /// leaves, so a failed action keeps the path's entry as it was.</summary>
    /// <param name="completed">Whether an action was done.</param>
    /// <returns>The manifest, a generation past <see cref="Base"/>.</returns>
    public HomeManifest ComposeManifest(Func<HomeAction, bool> completed) =>
        Base.Compose(Updates, Actions.Where(completed));

    /// <summary>Finds why it couldn't be committed: its pending record, or the manifest it leaves with any of its
    /// actions done, would be one Pen doesn't write. Checked before anything is changed, so such a plan is skipped
    /// whole rather than left halfway with a manifest that can't be written.</summary>
    /// <returns>Why, without naming a path, or null.</returns>
    public string? FindWhyNotCommittable()
    {
        try
        {
            HomePendingRecord.For(this).Format();
        }
        catch (FormatException error)
        {
            return error.Message;
        }
        // Each path that could have an entry once some of the actions are done, by the most bytes its entry could
        // take: the entry the updates leave it, or the one any action at it leaves.
        Dictionary<string, int> largest = new(StringComparer.Ordinal);
        foreach (var entry in Base.Entries)
            largest[entry.Path] = Measure(entry);
        foreach (var update in Updates)
        {
            if (update.Entry is null)
                largest.Remove(update.Path);
            else
                largest[update.Path] = Measure(update.Entry);
        }
        foreach (var action in Actions)
        {
            if (action.EntryAfter is { } entry)
                largest[action.Path] = Math.Max(largest.GetValueOrDefault(action.Path), Measure(entry));
        }
        if (largest.Count > HomeManifest.MaxEntries)
            return "the manifest it leaves would have more entries than Pen writes";
        // The manifest without entries, then each entry and a comma.
        long bytes;
        try
        {
            bytes = (Base with { Generation = Base.Generation + 1, Entries = [] }).Format().Length;
        }
        catch (FormatException error)
        {
            return error.Message;
        }
        foreach (var size in largest.Values)
            bytes += size + 1;
        return bytes <= HomeManifest.MaxBytes ? null : "the manifest it leaves would be larger than Pen writes";

        static int Measure(ManagedEntry entry) =>
            JsonSerializer.SerializeToUtf8Bytes(entry, HomeRecordJson.Default.ManagedEntry).Length;
    }
}

/// <summary>A change to a manifest's entry that needs no action in the home.</summary>
/// <param name="Path">The home-relative path.</param>
/// <param name="Entry">The entry from now on; null where Pen no longer manages the path.</param>
internal sealed record ManagedEntryUpdate(string Path, ManagedEntry? Entry);
