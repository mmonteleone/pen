namespace Pen.Shared.Control;

/// <summary>What the proxy's watcher says in its <see cref="ComponentStatus.Detail"/> that the CLI tells apart.
/// </summary>
internal static class WatcherDetails
{
    /// <summary>How many paths each of the watcher's lists of things to look at again is meant to hold, the
    /// <c>.git</c> files it keeps or waits on among them.</summary>
    public const int MaxTracked = 4096;

    /// <summary>What its detail starts with while it keeps or waits on more <c>.git</c> files than
    /// <see cref="MaxTracked"/>.</summary>
    public const string TooManyGitFiles = "too many .git files to check again";

    /// <summary>Its detail while no watch runs.</summary>
    public const string Unwatched = "behind: the tree isn't watched";

    /// <summary>Its detail while the running watch doesn't watch every directory.</summary>
    public const string PartlyWatched = "behind: part of the tree isn't watched";

    /// <summary>Its detail while the directories it doesn't watch are only ones whose watch was refused for want of
    /// permission, until it watches them on its next try.</summary>
    public const string Refused = "behind: a directory's watch was refused";
}
