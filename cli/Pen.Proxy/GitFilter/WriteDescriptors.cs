using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;

namespace Pen.Proxy.GitFilter;

/// <summary>
/// Write descriptors the server keeps open for files it created, so a create and the writes after it share one.
/// </summary>
/// <remarks>
/// <para>
/// Only files the server created belong here, kept by their IDs from the create until the server renames or removes
/// them (<see cref="Close"/>) or they've been idle for the idle timeout. The host doesn't touch the agent's new
/// temporary and lock files, so a kept descriptor can't outlive the file at its path.
/// </para>
/// <para>
/// A descriptor is used through a <see cref="Lease"/>. Closing one that's leased waits for the last lease to end,
/// and the sweeper passes over leased ones, so a write never finds its descriptor closed under it.
/// </para>
/// </remarks>
internal sealed class WriteDescriptors : IDisposable
{
    private readonly ConcurrentDictionary<ulong, Entry> _open = new();
    private readonly TimeProvider _time;
    private readonly int _capacity;
    private readonly TimeSpan _idleTimeout;
    private readonly ITimer _sweeper;

    /// <summary>Creates an empty cache and starts its sweeper, which looks for idle descriptors twice per timeout.
    /// </summary>
    /// <param name="time">The clock the sweeper runs on.</param>
    /// <param name="capacity">The most descriptors kept at once; past it, a new file's descriptor isn't kept.</param>
    /// <param name="idleTimeout">How long a descriptor is kept unused, more than zero.</param>
    public WriteDescriptors(TimeProvider time, int capacity, TimeSpan idleTimeout)
    {
        _time = time;
        _capacity = capacity;
        _idleTimeout = idleTimeout;
        var sweepInterval = idleTimeout / 2;
        _sweeper = time.CreateTimer(_ => SweepIdle(), null, sweepInterval, sweepInterval);
    }

    /// <summary>Gets the number of descriptors kept.</summary>
    public int Count => _open.Count;

    /// <summary>Keeps a new file's descriptor, which the cache then owns.</summary>
    /// <param name="id">The file's ID.</param>
    /// <param name="handle">Its write descriptor.</param>
    /// <returns>
    /// False if the cache is full or already has one for the ID; the caller still owns the descriptor then.
    /// </returns>
    public bool TryAdd(ulong id, SafeFileHandle handle)
    {
        if (_open.Count >= _capacity)
            return false;
        return _open.TryAdd(id, new Entry(handle, _time.GetTimestamp()));
    }

    /// <summary>Leases a kept descriptor, if there is one, marking it used.</summary>
    /// <returns>False if none is kept for the ID: the caller opens the file itself.</returns>
    public bool TryLease(ulong id, out Lease lease)
    {
        lease = default;
        if (!_open.TryGetValue(id, out var entry))
            return false;
        lock (entry.Gate)
        {
            if (entry.IsClosing)
                return false;
            entry.Leases++;
            entry.LastUsed = _time.GetTimestamp();
        }

        lease = new Lease(this, entry);
        return true;
    }

    /// <summary>Closes the descriptor kept for a file the server renamed or removed, once no lease holds it.</summary>
    public void Close(ulong id)
    {
        if (_open.TryRemove(id, out var entry))
            CloseWhenUnleased(entry);
    }

    /// <summary>Closes the descriptors no one has used for the idle timeout.</summary>
    /// <remarks>The sweeper runs this every half timeout.</remarks>
    public void SweepIdle()
    {
        foreach (var (id, entry) in _open)
        {
            lock (entry.Gate)
            {
                if (entry.Leases > 0 || _time.GetElapsedTime(entry.LastUsed) < _idleTimeout)
                    continue;
            }

            if (_open.TryRemove(new KeyValuePair<ulong, Entry>(id, entry)))
                CloseWhenUnleased(entry);
        }
    }

    /// <summary>Stops the sweeper and closes every descriptor once its leases end.</summary>
    public void Dispose()
    {
        _sweeper.Dispose();
        foreach (var id in _open.Keys)
            Close(id);
    }

    private static void CloseWhenUnleased(Entry entry)
    {
        lock (entry.Gate)
        {
            entry.IsClosing = true;
            if (entry.Leases > 0)
                return;
        }

        entry.Handle.Dispose();
    }

    private void Return(Entry entry)
    {
        lock (entry.Gate)
        {
            entry.Leases--;
            entry.LastUsed = _time.GetTimestamp();
            if (!entry.IsClosing || entry.Leases > 0)
                return;
        }

        entry.Handle.Dispose();
    }

    /// <summary>A kept descriptor in use, until the lease is disposed.</summary>
    /// <remarks>Dispose it once: a copy disposed again would end someone else's lease.</remarks>
    internal readonly struct Lease(WriteDescriptors owner, Entry entry) : IDisposable
    {
        /// <summary>Gets the write descriptor, open until the lease ends.</summary>
        public SafeFileHandle Handle => entry.Handle;

        /// <summary>Ends the lease.</summary>
        public void Dispose() => owner.Return(entry);
    }

    /// <summary>A kept descriptor and its use; its fields change only under <see cref="Gate"/>.</summary>
    internal sealed class Entry(SafeFileHandle handle, long lastUsed)
    {
        public Lock Gate { get; } = new();

        public SafeFileHandle Handle { get; } = handle;

        public long LastUsed { get; set; } = lastUsed;

        public int Leases { get; set; }

        public bool IsClosing { get; set; }
    }
}
