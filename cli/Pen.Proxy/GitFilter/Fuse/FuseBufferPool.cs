using System.Diagnostics.CodeAnalysis;
using Pen.Proxy.Configuration;

namespace Pen.Proxy.GitFilter.Fuse;

/// <summary>
/// The FUSE buffers every export's connection shares, a request buffer and a reply buffer to a pair, so the git
/// filter's buffer memory is bounded by <see cref="Capacity"/> pairs however many exports it serves.
/// </summary>
/// <remarks>
/// <para>
/// A connection takes a pair only once a request is there to read, and its server gives it back once the reply is
/// written, so an idle export holds none. Pairs are allocated as they're first needed, up to the capacity, and kept.
/// When every pair is out, a connection with a request to read waits in a queue, and each pair given back goes to the
/// first waiting, so a request is held up but never refused. A pair that can't be allocated fails the rent that asked
/// for it, and the waiters too once no pair is out whose return would reach them.
/// </para>
/// <para>
/// Each hand-out of a pair bumps its <see cref="FuseBuffers.Generation"/>, which its holder reads as it gets the pair
/// and gives back with it, so a pair given back by one that no longer holds it is refused, even while another does.
/// </para>
/// <para>
/// A pair isn't cleared when it's given back: see <see cref="FuseBuffers"/> for how no request's bytes reach another's
/// reply.
/// </para>
/// </remarks>
internal sealed class FuseBufferPool
{
    private readonly Lock _gate = new();
    private readonly Stack<FuseBuffers> _free;
    private readonly LinkedList<FuseBufferWaiter> _waiters = new();

    // Each under _gate. While a waiter is queued, every pair is out or being allocated (none is free and no more may
    // be allocated), and at least one is counted in _rented, whose return reaches the waiter.
    private int _created;
    private int _rented;

    /// <summary>Creates an empty pool.</summary>
    /// <param name="capacity">The most pairs it allocates.</param>
    public FuseBufferPool(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Capacity = capacity;
        _free = new Stack<FuseBuffers>(capacity);
    }

    /// <summary>Creates the git filter's pool, of <see cref="GitFilterOptions.MaxBufferPairs"/> pairs.</summary>
    public FuseBufferPool(GitFilterOptions options)
        : this(options.MaxBufferPairs)
    {
    }

    /// <summary>Gets the most pairs it allocates.</summary>
    public int Capacity { get; }

    /// <summary>Gets how many pairs it has allocated: as many as were ever out at once.</summary>
    public int Created
    {
        get
        {
            lock (_gate)
                return _created;
        }
    }

    /// <summary>Gets how many pairs are out now.</summary>
    public int Rented
    {
        get
        {
            lock (_gate)
                return _rented;
        }
    }

    /// <summary>Allocates each new pair; a seam for tests, which make it fail.</summary>
    internal Func<FuseBufferPool, FuseBuffers> Allocate { get; init; } = static pool => new FuseBuffers(pool);

    /// <summary>Takes a pair, if one is free or can be allocated.</summary>
    /// <returns>False if every pair is out.</returns>
    /// <exception cref="OutOfMemoryException">A new pair couldn't be allocated.</exception>
    public bool TryRent([NotNullWhen(true)] out FuseBuffers? buffers) => TryRentOrWait(null, out buffers);

    /// <summary>Takes a pair if one is free or can be allocated, and otherwise queues <paramref name="waiter"/> for
    /// the next one given back.</summary>
    /// <param name="waiter">The waiter to queue, or null not to wait. One already queued keeps its place.</param>
    /// <param name="buffers">The pair, when the result is true.</param>
    /// <returns>True with a pair; false if every pair is out, when the waiter, if any, gets one later.</returns>
    /// <exception cref="OutOfMemoryException">A new pair couldn't be allocated. The waiter isn't queued.</exception>
    public bool TryRentOrWait(FuseBufferWaiter? waiter, [NotNullWhen(true)] out FuseBuffers? buffers)
    {
        lock (_gate)
        {
            if (_free.TryPop(out buffers))
            {
                buffers.HandOut();
                _rented++;
                return true;
            }

            if (_created == Capacity)
            {
                if (waiter is not null && waiter.Node.List is null)
                    _waiters.AddLast(waiter.Node);
                return false;
            }

            _created++;
            _rented++;
        }

        // Allocated outside the lock: a pair is a couple of mebibytes.
        try
        {
            buffers = Allocate(this);
        }
        catch (OutOfMemoryException failure)
        {
            Unreserve(failure);
            throw;
        }
        buffers.HandOut();
        return true;
    }

    /// <summary>Takes back a pair, handing it to the first waiter if one is queued.</summary>
    /// <param name="buffers">The pair.</param>
    /// <param name="generation">Its <see cref="FuseBuffers.Generation"/> when the caller got it.</param>
    /// <exception cref="InvalidOperationException">The pair isn't this pool's, isn't out, or was handed out again
    /// since the caller got it.</exception>
    public void Return(FuseBuffers buffers, int generation)
    {
        FuseBufferWaiter? next;
        lock (_gate)
        {
            if (buffers.Pool != this || !buffers.IsRented || buffers.Generation != generation)
                throw new InvalidOperationException("FUSE buffers were given back that the caller doesn't hold");
            buffers.RequestLength = 0;
            next = _waiters.First?.Value;
            if (next is null)
            {
                buffers.IsRented = false;
                _rented--;
                _free.Push(buffers);
                return;
            }

            // Still out: it passes straight to the waiter, a new holder.
            _waiters.RemoveFirst();
            buffers.HandOut();
        }

        next.Deliver(buffers);
    }

    /// <summary>Gives up the slot of a pair that couldn't be allocated, failing every waiter if no pair is left out
    /// whose return would reach them.</summary>
    private void Unreserve(OutOfMemoryException failure)
    {
        List<FuseBufferWaiter>? stranded = null;
        lock (_gate)
        {
            _created--;
            _rented--;
            if (_rented == 0 && _waiters.Count > 0)
            {
                stranded = [];
                while (_waiters.First is { } node)
                {
                    _waiters.RemoveFirst();
                    stranded.Add(node.Value);
                }
            }
        }

        if (stranded is null)
            return;
        foreach (var waiter in stranded)
            waiter.Fail(failure);
    }
}
