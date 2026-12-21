using System.Text.Json;

namespace Pen.Homes;

/// <summary>What Pen manages in a repo's sandbox home (<c>home-manifest.json</c>, beside the home): each managed
/// path's kind, layer and state, and what Pen last installed there. It holds no contents.</summary>
/// <param name="Version">The format's version, <see cref="CurrentVersion"/>.</param>
/// <param name="Generation">How many refreshes have committed it: a pending record names the generation it applies
/// to, so one already committed is recognized.</param>
/// <param name="Home">The home it describes: Pen knows which before it writes one.</param>
/// <param name="Entries">Each managed path once, in ordinal order as Pen writes them.</param>
internal sealed record HomeManifest(
    int Version,
    long Generation,
    HomeIdentity Home,
    IReadOnlyList<ManagedEntry> Entries)
{
    /// <summary>The version Pen writes and reads.</summary>
    public const int CurrentVersion = 1;

    /// <summary>The most entries a manifest holds.</summary>
    public const int MaxEntries = 100_000;

    /// <summary>The most bytes Pen reads or writes for a manifest.</summary>
    public const int MaxBytes = 64 * 1024 * 1024;

    /// <summary>Gets the manifest of a home Pen has managed nothing in yet, populated or not.</summary>
    public static HomeManifest Empty(HomeIdentity home) => new(CurrentVersion, 0, home, []);

    /// <summary>Reads a manifest <see cref="Format"/> wrote.</summary>
    /// <exception cref="FormatException">It's too large, from another version of Pen, or not a manifest Pen writes:
    /// the message says which, without naming a path.</exception>
    public static HomeManifest Parse(ReadOnlySpan<byte> json) =>
        HomeRecordJson.Read<HomeManifest>(json, MaxBytes, CurrentVersion, manifest => manifest.FindProblem());

    /// <summary>Writes the manifest as JSON.</summary>
    /// <exception cref="FormatException">It's one <see cref="Parse"/> would refuse, so it isn't written.</exception>
    public byte[] Format()
    {
        if (FindProblem() is { } problem)
            throw new FormatException(problem);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(this, HomeRecordJson.Default.HomeManifest);
        return bytes.Length <= MaxBytes ? bytes : throw new FormatException("it's larger than Pen reads");
    }

    /// <summary>Gets the manifest a refresh or reset starting from this one commits: <paramref name="updates"/>,
    /// then the entry each of <paramref name="completed"/> leaves, so an action that wasn't done keeps its path's entry
    /// as the updates left it.</summary>
    /// <param name="updates">The changes that need no action, which stand whichever actions were done.</param>
    /// <param name="completed">The actions done, in the order they were planned.</param>
    /// <returns>The manifest, a generation past this one.</returns>
    public HomeManifest Compose(IEnumerable<ManagedEntryUpdate> updates, IEnumerable<HomeAction> completed)
    {
        var entries = Entries.ToDictionary(entry => entry.Path, StringComparer.Ordinal);
        foreach (var update in updates)
            Set(update.Path, update.Entry);
        foreach (var action in completed)
            Set(action.Path, action.EntryAfter);
        return new(CurrentVersion, checked(Generation + 1), Home,
            [.. entries.Values.OrderBy(entry => entry.Path, StringComparer.Ordinal)]);

        void Set(string path, ManagedEntry? entry)
        {
            if (entry is null)
                entries.Remove(path);
            else
                entries[path] = entry;
        }
    }

    /// <summary>Finds what's wrong with it.</summary>
    /// <returns>Why it isn't a manifest Pen writes, or null.</returns>
    private string? FindProblem()
    {
        if (Version != CurrentVersion)
            return "it was written by another version of Pen";
        if (Generation < 0)
            return "its generation is negative";
        // A refresh commits the next one.
        if (Generation == long.MaxValue)
            return "its generation can't go any higher";
        // Never applied to any home but the one it names.
        if (Home is null)
            return "it names no home";
        if (Entries.Count > MaxEntries)
            return "it has more entries than Pen writes";
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (var entry in Entries)
        {
            // The serializer doesn't hold a list's elements to their annotations.
            if (entry is null)
                return "it has an empty entry";
            if (entry.FindProblem() is { } problem)
                return problem;
            if (!seen.Add(entry.Path))
                return "it names a path twice";
        }
        return null;
    }
}
