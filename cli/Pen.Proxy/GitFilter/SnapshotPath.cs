namespace Pen.Proxy.GitFilter;

/// <summary>A file Git replaces by renaming a new one over it, which the git filter serves from snapshots.</summary>
/// <param name="GitDir">The git dir it's in, relative to the export ("" for the export's own).</param>
/// <param name="Kind">What a whole version of it looks like.</param>
internal readonly record struct SnapshotPath(string GitDir, SnapshotKind Kind);

/// <summary>What a whole version of a snapshot file looks like (see <see cref="FileSnapshots"/>).</summary>
internal enum SnapshotKind
{
    /// <summary>A git dir's index: its signature, and a trailing checksum of the rest.</summary>
    Index,

    /// <summary>HEAD, another pseudoref or a loose ref: lines, each ending in a newline, and small.</summary>
    Ref,

    /// <summary>A git dir's packed-refs: lines, each ending in a newline, which may be as large as an index.</summary>
    PackedRefs,

    /// <summary>A git dir's config, which needn't end in a newline.</summary>
    Config,
}
