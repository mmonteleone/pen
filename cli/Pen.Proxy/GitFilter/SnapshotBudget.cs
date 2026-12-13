using Pen.Proxy.Configuration;

namespace Pen.Proxy.GitFilter;

/// <summary>
/// The room every export's snapshots share (<see cref="GitFilterOptions.MaxSnapshotBytes"/>), so the bytes the git
/// filter holds as snapshots stay within one bound however many exports it serves.
/// </summary>
/// <remarks>
/// <para>
/// Each export's <see cref="FileSnapshots"/> joins it for the process's life, takes room in it for the versions it
/// holds and the reads it has under way, and gives the room back as it lets them go. It never holds more than
/// <see cref="MaxBytes"/> between them. When an export needs room that's taken, it lets go of its own superseded
/// versions first, then asks the others, the export looked up in least recently first, to let go of what they may
/// (<see cref="MakeRoom"/>), then lets go of its own current ones. A version that still doesn't fit is served from its
/// path, as a version over the bound always was.
/// </para>
/// <para>
/// Its lock is taken after an export's, never before, and is held across no call out. <see cref="MakeRoom"/> takes
/// each other export's lock in turn, so it's called holding none.
/// </para>
/// </remarks>
internal sealed class SnapshotBudget
{
    private readonly Lock _lock = new();

    /// <summary>The exports, the one looked up in least recently first.</summary>
    private readonly LinkedList<FileSnapshots> _byUse = [];

    /// <summary>The room every export's versions and reads under way take.</summary>
    private long _used;

    /// <summary>Creates an empty budget.</summary>
    /// <param name="maxBytes">The most room every export's snapshots take between them.</param>
    public SnapshotBudget(long maxBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 1);
        MaxBytes = maxBytes;
    }

    /// <summary>Gets the most room every export's snapshots take between them.</summary>
    public long MaxBytes { get; }

    /// <summary>Gets the room taken.</summary>
    public long Used
    {
        get
        {
            lock (_lock)
                return _used;
        }
    }

    /// <summary>Adds an export's snapshots, as looked up in last.</summary>
    /// <returns>Its place in the order of use, which <see cref="Touch"/> moves.</returns>
    public LinkedListNode<FileSnapshots> Join(FileSnapshots snapshots)
    {
        lock (_lock)
            return _byUse.AddLast(snapshots);
    }

    /// <summary>Notes that an export's snapshots were looked up in just now.</summary>
    /// <param name="place">Its place, from <see cref="Join"/>.</param>
    public void Touch(LinkedListNode<FileSnapshots> place)
    {
        lock (_lock)
        {
            if (place.List is null || place == _byUse.Last)
                return;
            _byUse.Remove(place);
            _byUse.AddLast(place);
        }
    }

    /// <summary>Tells whether room of a size is free.</summary>
    public bool Fits(long size)
    {
        lock (_lock)
            return _used + size <= MaxBytes;
    }

    /// <summary>Takes room if it's free, checking and taking under one hold of the lock, so exports taking room at
    /// once never take more than <see cref="MaxBytes"/> between them.</summary>
    /// <param name="bytes">The room to take, not negative.</param>
    /// <returns>False, taking nothing, if it isn't free (another export may have taken it since
    /// <see cref="Fits"/> said it was).</returns>
    public bool TryTake(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_lock)
        {
            if (_used + bytes > MaxBytes)
                return false;
            _used += bytes;
            return true;
        }
    }

    /// <summary>Gives back room <see cref="TryTake"/> took.</summary>
    /// <param name="bytes">The room to give back, not negative.</param>
    public void Release(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        lock (_lock)
            _used -= bytes;
    }

    /// <summary>Asks the exports other than <paramref name="asking"/>, the one looked up in least recently first, to
    /// let go of the versions they may until room of a size is free.</summary>
    /// <param name="asking">The export that needs the room, which holds no export's lock.</param>
    /// <param name="size">The room it needs.</param>
    /// <returns>Whether the room is free now; another export may take it before the caller does.</returns>
    public bool MakeRoom(FileSnapshots asking, long size)
    {
        FileSnapshots[] others;
        lock (_lock)
        {
            if (_used + size <= MaxBytes)
                return true;
            if (size > MaxBytes)
                return false;
            others = new FileSnapshots[_byUse.Count];
            _byUse.CopyTo(others, 0);
        }
        foreach (var other in others)
        {
            if (other != asking && other.LetGoFor(size))
                return true;
        }
        return Fits(size);
    }
}
