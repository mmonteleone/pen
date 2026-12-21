namespace Pen.Homes;

/// <summary>Something a refresh or reset left as it was, for whoever reports it.</summary>
/// <param name="Kind">What it left, and why.</param>
/// <param name="Path">The home-relative path; <see cref="HomePath.Root"/> where a whole layer couldn't be read.
/// It may come from a source or the home, so it's escaped when printed.</param>
internal sealed record HomeWarning(HomeWarningKind Kind, string Path)
{
    /// <summary>Gets what's at the path in the home, where that's why.</summary>
    public ObservedKind? Found { get; init; }

    /// <summary>Gets the layer that couldn't be read, for <see cref="HomeWarningKind.SourceUnknown"/>.</summary>
    public HomeLayer? Layer { get; init; }

    /// <summary>Gets why it couldn't be read, for <see cref="HomeWarningKind.SourceUnknown"/>.</summary>
    public SourceProblem? Problem { get; init; }
}

/// <summary>What a <see cref="HomeWarning"/> is about.</summary>
internal enum HomeWarningKind
{
    /// <summary>A symlink or special file is where a source has a file: it's kept as a local override, never
    /// opened or followed.</summary>
    NotARegularFile,

    /// <summary>Something other than a directory is where a source has a directory: it's kept as a local override
    /// that masks everything below it.</summary>
    NotADirectory,

    /// <summary>A directory is where a source has a file: it's kept as a local override.</summary>
    DirectoryInPlaceOfFile,

    /// <summary>The path, or a directory above it, couldn't be looked at or entered: it and everything below it were
    /// skipped, keeping what the manifest says of them.</summary>
    Inaccessible,

    /// <summary>The home's directory lists the path's name only under another spelling, by case or Unicode
    /// normalization, or a lookup of the name found something the listing doesn't name, or one whose names couldn't
    /// be listed: the file system may fold names, so the path may be the home's own file under another spelling. It
    /// and everything below it were skipped, keeping what the manifest says of them.</summary>
    NameCollision,

    /// <summary>A layer couldn't be read in full at the path: nothing from it or a lower layer was installed,
    /// updated or withdrawn there or below.</summary>
    SourceUnknown,

    /// <summary>A change planned at the path couldn't be made: what's there isn't what the plan found, or the file
    /// system refused it. It and everything below it were left as they were, keeping what the manifest says of them,
    /// and the next refresh tries again.</summary>
    ChangeFailed,
}
