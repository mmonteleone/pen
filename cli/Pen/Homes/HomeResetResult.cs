namespace Pen.Homes;

/// <summary>What resetting one managed path of a home comes to: a plan, or why there's none.</summary>
internal abstract record HomeResetResult
{
    private HomeResetResult()
    {
    }

    /// <summary>The reset can be made.</summary>
    /// <param name="Plan">What it does.</param>
    public sealed record Planned(HomePlan Plan) : HomeResetResult;

    /// <summary>The reset can't be made, and the override stays.</summary>
    /// <param name="Reason">Why.</param>
    /// <param name="Path">The path it's about: the one asked for, or the one above or below it that stops it.</param>
    public sealed record Refused(HomeResetRefusal Reason, string Path) : HomeResetResult
    {
        /// <summary>Gets what couldn't be read or reached, for <see cref="HomeResetRefusal.SourceUncertain"/> and
        /// <see cref="HomeResetRefusal.Inaccessible"/>.</summary>
        public IReadOnlyList<HomeWarning> Problems { get; init; } = [];
    }
}

/// <summary>Why a reset was refused (<see cref="HomeResetResult.Refused"/>).</summary>
internal enum HomeResetRefusal
{
    /// <summary>The path isn't a home-relative path.</summary>
    InvalidPath,

    /// <summary>Pen doesn't manage the path.</summary>
    NotManaged,

    /// <summary>A directory above it is a local override or deletion, which must be reset first.</summary>
    MaskedByAncestor,

    /// <summary>A layer couldn't be read in full at the path or below it.</summary>
    SourceUncertain,

    /// <summary>The path, or something above or below it, couldn't be looked at or entered, its directory's listing
    /// couldn't be read, or its name collides with another's in the home
    /// (<see cref="HomeWarningKind.NameCollision"/>).</summary>
    Inaccessible,

    /// <summary>The directory that holds it is gone, so nothing can be put there.</summary>
    ParentMissing,

    /// <summary>It's a directory with something in it the reset would have to remove.</summary>
    Populated,
}
