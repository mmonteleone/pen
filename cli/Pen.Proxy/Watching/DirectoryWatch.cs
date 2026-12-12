namespace Pen.Proxy.Watching;

/// <summary>Whether a directory the scanner entered is watched (<see cref="ITreeWatch.WatchDirectory"/>).</summary>
internal enum DirectoryWatch
{
    /// <summary>It's watched.</summary>
    Watched,

    /// <summary>Permission to read it was denied, as when its mode changed after the scanner gave its owner read, and
    /// the watch isn't <see cref="ITreeWatch.Complete"/> until it's watched; or it's gone: scan it again later, which
    /// watches it then.</summary>
    Denied,

    /// <summary>It couldn't be watched, as past the user's limit on watches: the watch isn't
    /// <see cref="ITreeWatch.Complete"/>.</summary>
    Unwatched,
}
