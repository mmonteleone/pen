namespace Pen.Proxy.GitFilter.Fuse;

/// <summary>A place in <see cref="FuseBufferPool"/>'s queue for a pair of buffers, reused from one wait to the next.
/// </summary>
internal sealed class FuseBufferWaiter
{
    private readonly Action<FuseBuffers> _deliver;
    private readonly Action<OutOfMemoryException> _fail;

    /// <summary>Creates the waiter.</summary>
    /// <param name="deliver">Takes the pair once one is free: called once for each wait that gets one, on the thread
    /// that gave the pair back and outside the pool's lock. It owns the pair from then on, and gives it back if it no
    /// longer needs it.</param>
    /// <param name="fail">Ends a wait instead when a pair couldn't be allocated and none is out whose return would
    /// reach it: called once for that wait, outside the pool's lock.</param>
    public FuseBufferWaiter(Action<FuseBuffers> deliver, Action<OutOfMemoryException> fail)
    {
        _deliver = deliver;
        _fail = fail;
        Node = new LinkedListNode<FuseBufferWaiter>(this);
    }

    /// <summary>Gets its place in the pool's queue, in it only while it waits there; under the pool's lock.</summary>
    internal LinkedListNode<FuseBufferWaiter> Node { get; }

    /// <summary>Hands it the pair it waited for.</summary>
    internal void Deliver(FuseBuffers buffers) => _deliver(buffers);

    /// <summary>Ends its wait with the failure to allocate a pair.</summary>
    internal void Fail(OutOfMemoryException failure) => _fail(failure);
}
