namespace Pen.Homes;

/// <summary>What a home path follows: the highest layer's file or directory there, nothing, or a layer that
/// couldn't be read before one was found.</summary>
internal abstract record SourceWinner
{
    private SourceWinner()
    {
    }

    /// <summary>No layer supplies the path, or a higher file hides it: confirmed absence.</summary>
    public sealed record Absent : SourceWinner
    {
        /// <summary>Gets the one instance.</summary>
        public static Absent Instance { get; } = new();
    }

    /// <summary>A layer's file wins the path.</summary>
    /// <param name="Layer">The highest layer that supplies it.</param>
    /// <param name="Content">Its fingerprint.</param>
    public sealed record File(HomeLayer Layer, FileFingerprint Content) : SourceWinner;

    /// <summary>A directory wins the path: the layers' directories there are merged by child name.</summary>
    /// <param name="Layer">The highest layer that supplies it.</param>
    public sealed record Directory(HomeLayer Layer) : SourceWinner;

    /// <summary>A layer couldn't be read where it would have decided the path, so no lower layer may.</summary>
    /// <param name="Layer">The layer.</param>
    /// <param name="Root">Its unknown path that covers this one (<see cref="HomeLayerSnapshot.Unknown"/>).</param>
    /// <param name="Problem">Why it couldn't be read.</param>
    public sealed record Unknown(HomeLayer Layer, string Root, SourceProblem Problem) : SourceWinner;
}
