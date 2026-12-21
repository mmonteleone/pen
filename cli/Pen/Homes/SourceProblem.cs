namespace Pen.Homes;

/// <summary>Why a layer's snapshot can't say what it holds at a path (<see cref="HomeLayerSnapshot.Unknown"/>).
/// </summary>
internal enum SourceProblem
{
    /// <summary>The path couldn't be read: a denied read, say.</summary>
    Unreadable,

    /// <summary>The path is a directory whose listing couldn't be read in full, so what's below it is unknown.
    /// </summary>
    IncompleteListing,

    /// <summary>The file changed while it was copied.</summary>
    ChangedDuringCopy,

    /// <summary>Staging stopped at its limits before it reached the path.</summary>
    StagingLimit,

    /// <summary>The path's name collides with another's by case or Unicode normalization.</summary>
    Collision,

    /// <summary>The path is a broken or unsafe link.</summary>
    UnsafeLink,
}
