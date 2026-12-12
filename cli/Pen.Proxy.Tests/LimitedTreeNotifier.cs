using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Watching;

namespace Pen.Proxy.Tests;

/// <summary>A notifier whose watches watch no more than <see cref="Limit"/> directories in a scan, as inotify does
/// past the user's limit on watches (which only root can lower): each directory past it isn't handed on, and the watch
/// isn't complete until a full scan finds room for every directory.</summary>
/// <param name="inner">The notifier each watch hands the rest on to.</param>
internal sealed class LimitedTreeNotifier(ITreeNotifier inner) : ITreeNotifier
{
    private int _limit = int.MaxValue;

    /// <summary>Gets or sets how many directories a watch watches between the starts of two full scans.</summary>
    public int Limit
    {
        get => Volatile.Read(ref _limit);
        set => Volatile.Write(ref _limit, value);
    }

    public ITreeWatch Watch(TreeRules rules, TreeNotices notices) =>
        new LimitedWatch(this, inner.Watch(rules, notices));

    private sealed class LimitedWatch(LimitedTreeNotifier notifier, ITreeWatch inner) : ITreeWatch
    {
        private int _watched;
        private bool _missed;
        private volatile bool _complete;

        public bool Complete => _complete && inner.Complete;

        public bool Refused => _complete && inner.Refused;

        public void Ping(long sequence) => inner.Ping(sequence);

        public DirectoryWatch WatchDirectory(
            SafeFileHandle directory, int parent, ReadOnlySpan<byte> name, out int watch)
        {
            if (++_watched > notifier.Limit)
            {
                watch = 0;
                _missed = true;
                _complete = false;
                return DirectoryWatch.Unwatched;
            }
            return inner.WatchDirectory(directory, parent, name, out watch);
        }

        public void FullScanStarting()
        {
            _watched = 0;
            _missed = false;
            inner.FullScanStarting();
        }

        public void FullScanFinished()
        {
            if (!_missed)
                _complete = true;
            inner.FullScanFinished();
        }

        public TreeNotice? Resolve(in TreeEvent change) => inner.Resolve(change);

        public void Dispose() => inner.Dispose();
    }
}
