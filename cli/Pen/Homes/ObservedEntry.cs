namespace Pen.Homes;

/// <summary>What is at a home path now, as a scan of the home found it without following links or opening anything
/// but regular files and directories.</summary>
/// <remarks>Only its factories make one, so a regular file always has its fingerprint.</remarks>
internal sealed record ObservedEntry
{
    private ObservedEntry(ObservedKind kind) => Kind = kind;

    /// <summary>Gets what's there.</summary>
    public ObservedKind Kind { get; }

    /// <summary>Gets the fingerprint of a regular file; null for anything else.</summary>
    public FileFingerprint? File { get; private init; }

    /// <summary>Gets the names in a directory, or null for anything else or where they couldn't all be listed.
    /// </summary>
    /// <remarks>A directory whose names aren't known is never taken to be empty.</remarks>
    public IReadOnlySet<string>? Children { get; private init; }

    /// <summary>Gets the entry for nothing at the path.</summary>
    public static ObservedEntry Missing { get; } = new(ObservedKind.Missing);

    /// <summary>Gets the entry for a symlink, never followed.</summary>
    public static ObservedEntry Symlink { get; } = new(ObservedKind.Symlink);

    /// <summary>Gets the entry for a FIFO, socket or device, never opened.</summary>
    public static ObservedEntry Special { get; } = new(ObservedKind.Special);

    /// <summary>Gets the entry for a path that couldn't be looked at.</summary>
    public static ObservedEntry Inaccessible { get; } = new(ObservedKind.Inaccessible);

    /// <summary>Gets the entry for a path whose parent can't be entered safely.</summary>
    public static ObservedEntry BlockedParent { get; } = new(ObservedKind.BlockedParent);

    /// <summary>Gets the entry for a regular file.</summary>
    public static ObservedEntry OfFile(FileFingerprint file) => new(ObservedKind.File) { File = file };

    /// <summary>Gets the entry for a directory holding <paramref name="children"/>, null where they couldn't all be
    /// listed.</summary>
    public static ObservedEntry OfDirectory(IReadOnlySet<string>? children) =>
        new(ObservedKind.Directory) { Children = children };

    /// <summary>Gets the fingerprint of what's there.</summary>
    /// <exception cref="InvalidOperationException">It's <see cref="ObservedKind.Inaccessible"/> or
    /// <see cref="ObservedKind.BlockedParent"/>, which nothing is planned over.</exception>
    public PathFingerprint ToFingerprint() => Kind switch
    {
        ObservedKind.Missing => PathFingerprint.Missing,
        ObservedKind.File when File is { } file => PathFingerprint.Of(file),
        ObservedKind.Directory => PathFingerprint.Directory,
        ObservedKind.Symlink => PathFingerprint.Symlink,
        ObservedKind.Special => PathFingerprint.Special,
        _ => throw new InvalidOperationException($"nothing is planned over a path that's {Kind}"),
    };
}

/// <summary>What kind of thing is at a home path now (<see cref="ObservedEntry"/>).</summary>
internal enum ObservedKind
{
    /// <summary>Nothing.</summary>
    Missing,

    /// <summary>A regular file, whatever its link count.</summary>
    File,

    /// <summary>A directory on the home's own file system.</summary>
    Directory,

    /// <summary>A symlink.</summary>
    Symlink,

    /// <summary>A FIFO, socket or device.</summary>
    Special,

    /// <summary>Something that couldn't be looked at, or a mount point, which is never crossed.</summary>
    Inaccessible,

    /// <summary>A directory above it can't be entered safely: it's a link, a mount point or isn't a directory.
    /// </summary>
    BlockedParent,
}
