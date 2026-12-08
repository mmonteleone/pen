namespace Pen.Proxy.GitFilter;

/// <summary>An export-wide reader/writer lock, held shared by most operations and exclusive by a few.</summary>
/// <remarks>
/// <para>
/// See <see cref="ExportFileSystem"/> for who takes it which way. Shared holders run together; an exclusive holder
/// runs alone. A waiting exclusive taker holds back new shared takers, so a steady stream of lookups can't starve it,
/// and releasing it lets in every shared taker that waited, before the next exclusive one.
/// </para>
/// <para>
/// It isn't reentrant: a holder that takes it again can deadlock behind a waiting exclusive taker. Take it once per
/// operation, before any <see cref="PathLocks"/> stripe.
/// </para>
/// </remarks>
internal sealed class ExportGate
{
    private readonly Lock _state = new();
    private readonly Queue<TaskCompletionSource> _exclusiveWaiters = new();
    private TaskCompletionSource _sharedWaiters = NewWaiter();
    private int _sharedWaiting;

    // The shared holders' count, or -1 while an exclusive holder has it.
    private int _holders;

    /// <summary>Takes the gate shared.</summary>
    /// <returns>The gate, released by disposing it once.</returns>
    public ValueTask<Held> SharedAsync()
    {
        Task waiting;
        lock (_state)
        {
            if (_holders >= 0 && _exclusiveWaiters.Count == 0)
            {
                _holders++;
                return ValueTask.FromResult(new Held(this, false));
            }

            _sharedWaiting++;
            waiting = _sharedWaiters.Task;
        }

        return WaitAsync(waiting, false);
    }

    /// <summary>Takes the gate exclusive, once every shared holder has released it.</summary>
    /// <returns>The gate, released by disposing it once.</returns>
    public ValueTask<Held> ExclusiveAsync()
    {
        TaskCompletionSource waiter;
        lock (_state)
        {
            if (_holders == 0)
            {
                _holders = -1;
                return ValueTask.FromResult(new Held(this, true));
            }

            waiter = NewWaiter();
            _exclusiveWaiters.Enqueue(waiter);
        }

        return WaitAsync(waiter.Task, true);
    }

    private async ValueTask<Held> WaitAsync(Task waiting, bool exclusive)
    {
        await waiting;
        return new Held(this, exclusive);
    }

    private void ReleaseShared()
    {
        TaskCompletionSource? next = null;
        lock (_state)
        {
            if (--_holders == 0 && _exclusiveWaiters.TryDequeue(out next))
                _holders = -1;
        }

        next?.SetResult();
    }

    private void ReleaseExclusive()
    {
        TaskCompletionSource? next;
        lock (_state)
        {
            if (_sharedWaiting > 0)
            {
                _holders = _sharedWaiting;
                _sharedWaiting = 0;
                next = _sharedWaiters;
                _sharedWaiters = NewWaiter();
            }
            else
            {
                _holders = _exclusiveWaiters.TryDequeue(out next) ? -1 : 0;
            }
        }

        next?.SetResult();
    }

    // Waiters resume on the thread pool, not inside the releaser's call.
    private static TaskCompletionSource NewWaiter() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The gate held one way, released when disposed.</summary>
    /// <remarks>Dispose it once: a copy disposed again would release a hold someone else now has.</remarks>
    internal readonly struct Held(ExportGate? gate, bool exclusive) : IDisposable
    {
        /// <summary>Releases the gate; nothing for a default instance.</summary>
        public void Dispose()
        {
            if (exclusive)
                gate?.ReleaseExclusive();
            else
                gate?.ReleaseShared();
        }
    }
}
