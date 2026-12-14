using Microsoft.Win32.SafeHandles;

namespace Pen.Proxy.Watching;

/// <summary>A running watch of a tree (<see cref="ITreeNotifier.Watch"/>), which can measure how long its
/// notifications take to come through.</summary>
/// <remarks>A watch that adds a watch to each directory itself (inotify) is told of each directory by the scanner as it
/// enters it, before it lists it, and names the changes it queues by the directories it was told of; one that watches
/// the whole tree on its own, and queues changes by their paths, needs neither.</remarks>
internal interface ITreeWatch : IDisposable
{
    /// <summary>Gets whether every directory the scanner has entered since the last full scan began is watched, and
    /// a full scan has finished since the watch started.</summary>
    public bool Complete => true;

    /// <summary>Gets whether the directories that aren't watched (see <see cref="Complete"/>) are only ones whose
    /// watch was refused for want of permission, as when a directory's mode changed after the scanner opened it.
    /// </summary>
    public bool Refused => false;

    /// <summary>Sends canary <paramref name="sequence"/> through the same delivery as the tree's notifications; it
    /// comes back to <see cref="TreeNotices.Echoed"/> once through.</summary>
    /// <param name="sequence">The canary's number, more than any sent to this watch before.</param>
    /// <exception cref="IOException">It couldn't be sent.</exception>
    /// <exception cref="UnauthorizedAccessException">It couldn't be sent.</exception>
    public void Ping(long sequence);

    /// <summary>Watches the directory open as <paramref name="directory"/>, which the scanner has just entered.
    /// </summary>
    /// <param name="directory">The directory, open; not disposed.</param>
    /// <param name="parent">The watch descriptor of the directory it's in (<paramref name="watch"/> of the call for
    /// that one), or zero when it isn't known.</param>
    /// <param name="name">Its name in that directory; empty for the tree's root.</param>
    /// <param name="watch">Its watch descriptor, once watched; zero when the watch has none.</param>
    /// <returns>Whether it's watched.</returns>
    public DirectoryWatch WatchDirectory(
        SafeFileHandle directory, int parent, ReadOnlySpan<byte> name, out int watch)
    {
        watch = 0;
        return DirectoryWatch.Watched;
    }

    /// <summary>Notes that a scan of the whole tree is starting.</summary>
    public void FullScanStarting()
    {
    }

    /// <summary>Notes that the scan of the whole tree started last has finished.</summary>
    public void FullScanFinished()
    {
    }

    /// <summary>Decides what a change this watch queued asks of the watcher, and does what it asks of the watch.
    /// </summary>
    /// <param name="change">A change read from <see cref="TreeNotices"/> that isn't <see cref="TreeNotices.ByPath"/>.
    /// </param>
    /// <returns>The notice, or null when it asks nothing of the scanner: it's this watch's own, or from an earlier
    /// watch.</returns>
    public TreeNotice? Resolve(in TreeEvent change) => null;
}
