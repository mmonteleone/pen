using Pen.Proxy.Platform;

namespace Pen.Proxy.Watching;

/// <summary>A change read from <see cref="TreeNotices"/>, as its notifier queued it.</summary>
/// <param name="source">Who queued it: <see cref="TreeNotices.ByPath"/>, or the number of the watch whose
/// notifications it came from (<see cref="TreeNotices.NewSource"/>).</param>
/// <param name="watch">The watch descriptor of the directory it's in, for a watch's own; zero by path.</param>
/// <param name="mask">What happened: an inotify mask, which by path is <see cref="InotifyMask.Create"/> for an entry
/// that appeared and <see cref="InotifyMask.Modify"/> for a file whose content changed.</param>
/// <param name="name">The entry's name in that directory, or by path its path relative to the tree; valid until the
/// next read.</param>
/// <param name="queued">When it was queued, as a timestamp of the watcher's clock.</param>
internal readonly ref struct TreeEvent(int source, int watch, InotifyMask mask, ReadOnlySpan<byte> name, long queued)
{
    public int Source { get; } = source;

    public int Watch { get; } = watch;

    public InotifyMask Mask { get; } = mask;

    public ReadOnlySpan<byte> Name { get; } = name;

    public long Queued { get; } = queued;
}
