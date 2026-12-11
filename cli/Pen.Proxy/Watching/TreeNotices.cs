using System.Threading.Tasks.Sources;
using Pen.Proxy.Platform;

namespace Pen.Proxy.Watching;

/// <summary>The changes in a working tree the watcher has yet to read, in the order they came, and the canaries sent
/// through its watch to measure how long they take to come through.</summary>
/// <remarks>
/// <para>It's the one queue between a notifier and the watcher's loop. A watch's reader queues each event as it reads
/// it, stamped with when (<see cref="Offer"/>), sorting and dropping nothing; the loop reads them in order
/// (<see cref="TryRead"/>) and decides what each asks; and the heartbeat looks at how long the oldest has waited
/// (<see cref="OldestQueued"/>). So every change waits where the heartbeat sees it, and the canary, queued the same
/// way, comes back only once the loop has read what came before it.</para>
/// <para>It's bounded: up to its capacity in changes, with room for 32 bytes of names a change. A change that doesn't
/// fit is dropped, and the watcher is told to scan the whole tree instead (<see cref="TakeLost"/>), as it is when the
/// kernel's own queue overflowed, and when notifications fail (<see cref="TakeFailure"/>). Its storage grows as it
/// fills, up to that bound; queuing and reading a change allocate nothing otherwise.</para>
/// <para>Writers call in on their own threads, and the heartbeat from a timer; one lock orders them, taken once for
/// all the events of one read. Only the loop reads, and waits (<see cref="WaitAsync"/>), which allocates nothing
/// either: under a flood it waits and wakes for each read.</para>
/// </remarks>
internal sealed class TreeNotices : IValueTaskSource, IDisposable
{
    /// <summary>The source of a change a notifier queued by its path (<see cref="Appeared"/>, <see cref="Changed"/>).
    /// </summary>
    public const int ByPath = 0;

    /// <summary>How many bytes of names it holds for each change it can hold.</summary>
    private const int NameBytesPerChange = 32;

    /// <summary>How many changes it has room for before it first grows.</summary>
    private const int InitialChanges = 256;

    /// <summary>How many canaries' send times it keeps: enough for twice the watcher's <c>MaxLag</c> at the
    /// heartbeat's rate. One older than they reach is older than that.</summary>
    private const int KeptCanaries = 16;

    private readonly TreeRules _rules;
    private readonly int _capacity;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Lock _canaryGate = new();

    // The changes, a ring from _first, and their names, a ring of bytes from _namesFirst, each name where the one
    // before it ends.
    private Change[] _changes;
    private byte[] _names;
    private int _first;
    private int _count;
    private int _namesFirst;
    private int _namesUsed;

    // The name of the change read last: the loop's.
    private byte[] _read = new byte[256];

    // The loop's wait: whether it waits, what it awaits, its timer, and what ends it when it's cancelled.
    private bool _waiting;
    private ManualResetValueTaskSourceCore<bool> _wait = new() { RunContinuationsAsynchronously = true };
    private ITimer? _waitTimer;
    private CancellationTokenRegistration _waitCancellation;

    private Exception? _failure;
    private bool _lost;
    private int _sources;

    // When each kept canary was sent, by its number modulo KeptCanaries.
    private readonly long[] _sentAt = new long[KeptCanaries];

    // The first canary that counts, the next one's number, and the highest that came back.
    private long _firstCanary = 1;
    private long _nextCanary = 1;
    private long _echoed;

    /// <summary>Creates an empty queue.</summary>
    /// <param name="rules">The tree, which a change queued by its path is relative to.</param>
    /// <param name="capacity">How many changes it holds.</param>
    /// <param name="time">The clock a change queued by its path is stamped with.</param>
    public TreeNotices(TreeRules rules, int capacity, TimeProvider time)
    {
        _rules = rules;
        _capacity = capacity;
        _time = time;
        var initial = Math.Min(capacity, InitialChanges);
        _changes = new Change[initial];
        _names = new byte[initial * NameBytesPerChange];
    }

    /// <summary>Gets whether a change waits to be read.</summary>
    public bool Pending
    {
        get
        {
            lock (_gate)
                return _count > 0;
        }
    }

    /// <summary>Gets whether a change was dropped, or the kernel's queue overflowed, since the last
    /// <see cref="TakeLost"/>.</summary>
    public bool Lost
    {
        get
        {
            lock (_gate)
                return _lost;
        }
    }

    /// <summary>Gets whether notifications failed since the last <see cref="TakeFailure"/>.</summary>
    public bool HasFailed
    {
        get
        {
            lock (_gate)
                return _failure is not null;
        }
    }

    /// <summary>Numbers a new watch, so the changes it queues can be told from an earlier watch's.</summary>
    /// <returns>A number more than <see cref="ByPath"/> and any before it.</returns>
    public int NewSource() => Interlocked.Increment(ref _sources);

    /// <summary>Queues the inotify events one read returned, in order, each stamped <paramref name="queued"/>.
    /// </summary>
    /// <param name="source">The watch whose instance they were read from (<see cref="NewSource"/>).</param>
    /// <param name="events">The events, as <c>read</c> returned them (<see cref="InotifyEvents"/>).</param>
    /// <param name="queued">When they were read, as a timestamp of the watcher's clock.</param>
    public void Offer(int source, ReadOnlySpan<byte> events, long queued)
    {
        lock (_gate)
        {
            while (InotifyEvents.TryReadNext(ref events, out var watch, out var mask, out var name))
            {
                if ((mask & InotifyMask.QueueOverflow) != 0)
                    _lost = true;
                else
                    Append(source, watch, mask, name, queued);
            }
            Wake();
        }
    }

    /// <summary>Queues that an entry appeared at <paramref name="fullPath"/>: made there, or moved or renamed there.
    /// </summary>
    public void Appeared(string fullPath) => OfferPath(fullPath, InotifyMask.Create);

    /// <summary>Queues that the content of the file at <paramref name="fullPath"/> changed.</summary>
    public void Changed(string fullPath) => OfferPath(fullPath, InotifyMask.Modify);

    /// <summary>Reports that notifications failed, so some may be missing, and the watch may no longer report every
    /// directory.</summary>
    /// <param name="error">Why.</param>
    public void Failed(Exception error)
    {
        lock (_gate)
        {
            _failure = error;
            Wake();
        }
    }

    /// <summary>Reads the oldest change, for the watcher's loop alone.</summary>
    /// <param name="change">The change, whose name holds until the next read.</param>
    /// <returns>False when none waits.</returns>
    public bool TryRead(out TreeEvent change)
    {
        Change read;
        lock (_gate)
        {
            if (_count == 0)
            {
                change = default;
                return false;
            }
            read = _changes[_first];
            if (read.NameLength > _read.Length)
                _read = new byte[Math.Max(read.NameLength, _read.Length * 2)];
            CopyOut(read.NameStart, _read.AsSpan(0, read.NameLength));
            _first = (_first + 1) % _changes.Length;
            _count--;
            _namesFirst = (read.NameStart + read.NameLength) % _names.Length;
            _namesUsed -= read.NameLength;
        }
        change = new TreeEvent(read.Source, read.Watch, read.Mask, _read.AsSpan(0, read.NameLength), read.Queued);
        return true;
    }

    /// <summary>Finds when the oldest change waiting was queued.</summary>
    /// <returns>That timestamp, or null when none waits.</returns>
    public long? OldestQueued()
    {
        lock (_gate)
            return _count > 0 ? _changes[_first].Queued : null;
    }

    /// <summary>Waits until a change waits, or a change was lost, or notifications failed, or for
    /// <paramref name="wait"/> (infinite: no limit); for the loop alone, one wait at a time.</summary>
    /// <param name="wait">How long to wait at most.</param>
    /// <param name="cancellationToken">Ends the wait, with <see cref="OperationCanceledException"/>.</param>
    public ValueTask WaitAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var timedOut = wait != Timeout.InfiniteTimeSpan && wait <= TimeSpan.Zero;
            if (_count > 0 || _lost || _failure is not null || timedOut)
                return ValueTask.CompletedTask;
            _wait.Reset();
            _waiting = true;
        }
        if (wait != Timeout.InfiniteTimeSpan)
        {
            _waitTimer ??= _time.CreateTimer(
                static state => ((TreeNotices)state!).EndWait(cancelled: false),
                this,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            _waitTimer.Change(wait, Timeout.InfiniteTimeSpan);
        }
        _waitCancellation = cancellationToken.UnsafeRegister(
            static state => ((TreeNotices)state!).EndWait(cancelled: true), this);
        return new ValueTask(this, _wait.Version);
    }

    public void Dispose() => _waitTimer?.Dispose();

    void IValueTaskSource.GetResult(short token)
    {
        _waitCancellation.Dispose();
        _waitTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _wait.GetResult(token);
    }

    ValueTaskSourceStatus IValueTaskSource.GetStatus(short token) => _wait.GetStatus(token);

    void IValueTaskSource.OnCompleted(
        Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
        _wait.OnCompleted(continuation, state, token, flags);

    /// <summary>Takes the last failure reported since the last call.</summary>
    /// <returns>It, or null when there was none.</returns>
    public Exception? TakeFailure()
    {
        lock (_gate)
        {
            var failure = _failure;
            _failure = null;
            return failure;
        }
    }

    /// <summary>Tells whether a change was dropped, or the kernel's queue overflowed, since the last call.</summary>
    public bool TakeLost()
    {
        lock (_gate)
        {
            var lost = _lost;
            _lost = false;
            return lost;
        }
    }

    /// <summary>Numbers a canary about to be sent, remembering it was sent now.</summary>
    /// <returns>Its number, for <see cref="ITreeWatch.Ping"/>.</returns>
    public long NextCanary()
    {
        lock (_canaryGate)
        {
            var sequence = _nextCanary++;
            _sentAt[sequence % KeptCanaries] = _time.GetTimestamp();
            return sequence;
        }
    }

    /// <summary>Stops counting the canaries sent so far, as when the watch they went through is replaced.</summary>
    public void ForgetCanaries()
    {
        lock (_canaryGate)
            _firstCanary = _nextCanary;
    }

    /// <summary>Reports that canary <paramref name="sequence"/> came through (<see cref="ITreeWatch.Ping"/>), and so
    /// did each sent before it, or never will.</summary>
    public void Echoed(long sequence)
    {
        lock (_canaryGate)
            _echoed = Math.Max(_echoed, sequence);
    }

    /// <summary>Finds when the oldest canary that counts and hasn't come back was sent.</summary>
    /// <returns>That timestamp, or null when none is out. Past the kept send times, the oldest kept, which is out
    /// too, and long enough.</returns>
    public long? CanaryOutSince()
    {
        lock (_canaryGate)
        {
            var oldest = Math.Max(_echoed + 1, _firstCanary);
            if (oldest >= _nextCanary)
                return null;
            oldest = Math.Max(oldest, _nextCanary - KeptCanaries);
            return _sentAt[oldest % KeptCanaries];
        }
    }

    private void OfferPath(string fullPath, InotifyMask mask)
    {
        if (_rules.RelativePath(fullPath) is not { } relative)
            return;
        lock (_gate)
        {
            Append(ByPath, 0, mask, relative, _time.GetTimestamp());
            Wake();
        }
    }

    /// <summary>Queues a change, or drops it and notes that one was lost when there's no room. The caller holds the
    /// lock.</summary>
    private void Append(int source, int watch, InotifyMask mask, ReadOnlySpan<byte> name, long queued)
    {
        if ((_count == _changes.Length || _namesUsed + name.Length > _names.Length) && !TryGrow(name.Length))
        {
            _lost = true;
            return;
        }
        var nameStart = (_namesFirst + _namesUsed) % _names.Length;
        var tail = Math.Min(name.Length, _names.Length - nameStart);
        name[..tail].CopyTo(_names.AsSpan(nameStart));
        name[tail..].CopyTo(_names);
        _changes[(_first + _count) % _changes.Length] = new Change(queued, source, watch, mask, nameStart, name.Length);
        _count++;
        _namesUsed += name.Length;
    }

    /// <summary>Makes room for one more change with a name <paramref name="nameLength"/> long, if its bound allows,
    /// laying what it holds out again from the start. The caller holds the lock.</summary>
    private bool TryGrow(int nameLength)
    {
        var changes = _changes.Length;
        if (_count == changes)
            changes = Math.Min(changes * 2, _capacity);
        var names = _names.Length;
        var maxNames = (long)_capacity * NameBytesPerChange;
        while (_namesUsed + nameLength > names && names < maxNames)
            names = (int)Math.Min(names * 2L, maxNames);
        if (_count == changes || _namesUsed + nameLength > names)
            return false;

        var grownChanges = new Change[changes];
        var grownNames = new byte[names];
        var at = 0;
        for (var i = 0; i < _count; i++)
        {
            var change = _changes[(_first + i) % _changes.Length];
            CopyOut(change.NameStart, grownNames.AsSpan(at, change.NameLength));
            grownChanges[i] = change with { NameStart = at };
            at += change.NameLength;
        }
        _changes = grownChanges;
        _names = grownNames;
        _first = 0;
        _namesFirst = 0;
        return true;
    }

    /// <summary>Copies a name out of the ring of names, from <paramref name="start"/>.</summary>
    private void CopyOut(int start, Span<byte> name)
    {
        var tail = Math.Min(name.Length, _names.Length - start);
        _names.AsSpan(start, tail).CopyTo(name);
        _names.AsSpan(0, name.Length - tail).CopyTo(name[tail..]);
    }

    /// <summary>Wakes the loop if it waits. The caller holds the lock.</summary>
    private void Wake()
    {
        if (!_waiting)
            return;
        _waiting = false;
        _wait.SetResult(true);
    }

    /// <summary>Ends the loop's wait, if it still waits: its time is up, or it was cancelled.</summary>
    private void EndWait(bool cancelled)
    {
        lock (_gate)
        {
            if (!_waiting)
                return;
            _waiting = false;
            if (cancelled)
                _wait.SetException(new OperationCanceledException());
            else
                _wait.SetResult(true);
        }
    }

    /// <summary>A change queued, its name in the ring of names.</summary>
    private readonly record struct Change(
        long Queued, int Source, int Watch, InotifyMask Mask, int NameStart, int NameLength);
}
