using Pen.Proxy.Watching;

namespace Pen.Proxy.Tests;

/// <summary>A tree notifier that reports nothing on its own but each canary, at once: the test reports through
/// <see cref="Notices"/>, such as a failure, can make watching fail to start (<see cref="Refuses"/>), and can hold the
/// canaries up (<see cref="HoldsCanaries"/>).</summary>
internal sealed class ScriptedTreeNotifier : ITreeNotifier
{
    private readonly Lock _gate = new();
    private readonly List<ScriptedWatch> _watches = [];
    private bool _refuses;
    private bool _treeMissing;
    private bool _holdsCanaries;
    private int _refused;

    /// <summary>Gets or sets whether watching fails to start, as it does when the user's inotify instances are used
    /// up.</summary>
    public bool Refuses
    {
        get
        {
            lock (_gate)
                return _refuses;
        }
        set
        {
            lock (_gate)
                _refuses = value;
        }
    }

    /// <summary>Gets or sets whether watching fails to start as <see cref="FileSystemWatcher"/> does when the tree
    /// isn't there: with an <see cref="ArgumentException"/>.</summary>
    public bool TreeMissing
    {
        get
        {
            lock (_gate)
                return _treeMissing;
        }
        set
        {
            lock (_gate)
                _treeMissing = value;
        }
    }

    /// <summary>Gets or sets whether canaries are held up, as they are behind changes the loop hasn't read yet; once
    /// it's cleared, the next canary comes back.</summary>
    public bool HoldsCanaries
    {
        get
        {
            lock (_gate)
                return _holdsCanaries;
        }
        set
        {
            lock (_gate)
                _holdsCanaries = value;
        }
    }

    /// <summary>Gets what each watch reports as it starts, before the watcher's first scan, if anything.</summary>
    public Action<TreeNotices>? OnWatch { get; init; }

    /// <summary>Gets how many times watching failed to start.</summary>
    public int Refused
    {
        get
        {
            lock (_gate)
                return _refused;
        }
    }

    /// <summary>Gets the queue the current watch reports to.</summary>
    public TreeNotices Notices
    {
        get
        {
            lock (_gate)
                return _watches[^1].Notices;
        }
    }

    /// <summary>Gets how many times watching started, not counting those that failed to.</summary>
    public int Started
    {
        get
        {
            lock (_gate)
                return _watches.Count;
        }
    }

    /// <summary>Gets how many watches are running: started and not yet stopped.</summary>
    public int Running
    {
        get
        {
            lock (_gate)
                return _watches.Count(watch => !watch.Stopped);
        }
    }

    public ITreeWatch Watch(TreeRules rules, TreeNotices notices)
    {
        var watch = new ScriptedWatch(this, notices);
        lock (_gate)
        {
            if (_refuses)
            {
                _refused++;
                throw new IOException("The configured user limit (128) on the number of inotify instances has been "
                    + "reached");
            }
            if (_treeMissing)
            {
                _refused++;
                throw new ArgumentException($"The directory name '{rules.Tree}' does not exist.", "path");
            }
            _watches.Add(watch);
        }
        OnWatch?.Invoke(notices);
        return watch;
    }

    private sealed class ScriptedWatch(ScriptedTreeNotifier notifier, TreeNotices notices) : ITreeWatch
    {
        public TreeNotices Notices { get; } = notices;

        public bool Stopped { get; private set; }

        public void Ping(long sequence)
        {
            if (!notifier.HoldsCanaries)
                Notices.Echoed(sequence);
        }

        public void Dispose() => Stopped = true;
    }
}
