using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks.Sources;
using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Platform;

namespace Pen.Proxy.GitFilter.Fuse;

/// <summary>
/// A FUSE connection's device: the descriptor start.sh opened /dev/fuse on and mounted the git filter with (Linux
/// only).
/// </summary>
/// <remarks>
/// <para>
/// The descriptor is non-blocking. A read first tries the device on the caller's thread; when no request is waiting,
/// it waits its turn in a queue that one reader thread serves: the thread polls the device while a read waits, and
/// reads the next request into the read at the head. So a busy connection is read without a thread hop, an idle one
/// holds one thread in poll(2) rather than one per worker, and each request wakes one read. A read cancelled while
/// it waits ends at once; one whose request is being read gets it, so no request is lost to a cancellation.
/// </para>
/// <para>
/// Each request is read into a pair of buffers from the pool, taken only once there may be a request to read: the
/// caller's thread takes a pair for its try and gives it back when no request is there, and the reader thread takes
/// one once poll says the device is readable. With every pair out, the reader thread queues for the next pair given
/// back and meanwhile polls only its eventfd, which the delivery signals; the request stays in the device until then.
/// A read waiting in the queue holds no buffers, and neither does the reader thread while no read waits: a pair
/// delivered once there's no read to take it, or once the channel has stopped, goes straight back. A pair that can't
/// be allocated fails the channel as a failed read does.
/// </para>
/// <para>
/// The device reads 0 bytes or fails with ENODEV once the connection is gone (the file system unmounted, or its mount
/// namespace gone with the target's processes), and from then on every read returns null. A reply the kernel no
/// longer waits for (ENOENT) writes as false. Any other failure fails the read or write, and every read after it.
/// </para>
/// </remarks>
internal sealed class FuseDeviceChannel : IFuseChannel, IDisposable
{
    private readonly SafeFileHandle _device;
    private readonly SafeFileHandle _wake;
    private readonly FuseBufferPool _pool;
    private readonly FuseBufferWaiter _bufferWaiter;
    private readonly Lock _gate = new();
    private readonly LinkedList<PendingRead> _waiting = new();
    private readonly Stack<PendingRead> _free = new();

    // Each under _gate.
    private bool _ended;
    private Exception? _failure;
    private bool _disposed;

    // Under _gate: whether the reader thread waits in the pool's queue, which it joins only while it holds no pair and
    // none is delivered; and the pair the pool delivered, until the reader thread takes it.
    private bool _awaitingBuffers;
    private FuseBuffers? _delivered;
    private int _deliveredGeneration;

    /// <summary>Serves a FUSE device on <paramref name="device"/>, which it owns from now on.</summary>
    /// <param name="device">A descriptor that reads one whole message at a time: /dev/fuse, or in tests a sequenced
    /// packet socket. It's made non-blocking and closed on exec.</param>
    /// <param name="pool">The buffers requests are read into, which every connection shares.</param>
    /// <exception cref="IOException">The descriptor's flags can't be set, or the reader's eventfd can't be opened.
    /// </exception>
    internal FuseDeviceChannel(SafeFileHandle device, FuseBufferPool pool)
    {
        Native.MakeNonBlockingAndCloseOnExec(device);
        _device = device;
        _pool = pool;
        _bufferWaiter = new FuseBufferWaiter(Deliver, failure => Fail(AllocationFailed(failure)));
        _wake = Native.OpenEventFd();
        new Thread(Serve) { IsBackground = true, Name = "git filter FUSE reader" }.Start();
    }

    /// <summary>Serves the FUSE device open on the inherited descriptor <paramref name="descriptor"/>.</summary>
    /// <param name="descriptor">The descriptor, which the channel owns from now on, and closes if it fails.</param>
    /// <param name="pool">The buffers requests are read into, which every connection shares.</param>
    /// <returns>The channel.</returns>
    /// <exception cref="IOException">The descriptor isn't open on /dev/fuse to read and write, or can't be set up.
    /// </exception>
    public static FuseDeviceChannel Open(int descriptor, FuseBufferPool pool)
    {
        var device = new SafeFileHandle(descriptor, ownsHandle: true);
        try
        {
            if (!Native.IsFuseDevice(device))
                throw new IOException($"descriptor {descriptor} isn't open on /dev/fuse to read and write");
            return new FuseDeviceChannel(device, pool);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    /// <summary>Gets whether the channel has ended, failed or been disposed, which stops the reader thread.</summary>
    /// <remarks>Read under <see cref="_gate"/>.</remarks>
    private bool IsStopped => _disposed || _ended || _failure is not null;

    public ValueTask<FuseBuffers?> ReadAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<FuseBuffers?>(cancellationToken);
        lock (_gate)
        {
            if (_failure is { } failure)
                return ValueTask.FromException<FuseBuffers?>(failure);
            if (_ended)
                return ValueTask.FromResult<FuseBuffers?>(null);
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        // A request that's already there is read on this thread, into a pair given back if there's none. With every
        // pair out, the read waits its turn instead, as the reader thread waits its turn in the pool's queue.
        FuseBuffers? buffers;
        try
        {
            _pool.TryRent(out buffers);
        }
        catch (OutOfMemoryException exception)
        {
            var failure = AllocationFailed(exception);
            Fail(failure);
            return ValueTask.FromException<FuseBuffers?>(failure);
        }

        if (buffers is not null)
        {
            var generation = buffers.Generation;
            DeviceRead outcome;
            int count;
            try
            {
                outcome = Native.ReadDevice(_device, buffers.Request, out count);
            }
            catch (IOException failure)
            {
                buffers.Return(generation);
                Fail(failure);
                return ValueTask.FromException<FuseBuffers?>(failure);
            }
            catch
            {
                buffers.Return(generation);
                throw;
            }

            if (outcome is DeviceRead.Read)
            {
                buffers.RequestLength = count;
                return ValueTask.FromResult<FuseBuffers?>(buffers);
            }

            buffers.Return(generation);
            if (outcome is DeviceRead.Ended)
            {
                End();
                return ValueTask.FromResult<FuseBuffers?>(null);
            }
        }

        return Wait(cancellationToken);
    }

    public ValueTask<bool> WriteAsync(ReadOnlyMemory<byte> reply) =>
        ValueTask.FromResult(Native.WriteDevice(_device, reply.Span));

    /// <summary>Stops the reader and closes the device; reads still waiting fail.</summary>
    public void Dispose()
    {
        List<PendingRead> waiting;
        FuseBuffers? delivered;
        int generation;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            waiting = TakeWaiting();
            delivered = TakeDelivered(out generation);
        }
        delivered?.Return(generation);
        foreach (var pending in waiting)
            pending.Complete(new ObjectDisposedException(nameof(FuseDeviceChannel)));
        Wake();
        // Each closes once a call the reader is in returns; the reader stops at its next.
        _device.Dispose();
        _wake.Dispose();
    }

    /// <summary>Queues a read for the reader thread.</summary>
    private ValueTask<FuseBuffers?> Wait(CancellationToken cancellationToken)
    {
        PendingRead pending;
        lock (_gate)
        {
            pending = _free.Count > 0 ? _free.Pop() : new PendingRead(this);
            pending.Start(cancellationToken);
        }
        var token = pending.Token;
        // Registered before it's queued, so a cancellation can't reach a read already completed and reused.
        pending.Register();

        Exception? settled = null;
        var queued = false;
        lock (_gate)
        {
            if (pending.CancelRequested)
            {
                settled = new OperationCanceledException(cancellationToken);
            }
            else if (_failure is not null || _disposed || _ended)
            {
                settled = Settled();
            }
            else
            {
                _waiting.AddLast(pending.Node);
                queued = true;
            }
        }

        if (queued)
            Wake();
        else if (settled is null)
            pending.Complete((FuseBuffers?)null);
        else
            pending.Complete(settled);
        return new ValueTask<FuseBuffers?>(pending, token);
    }

    /// <summary>The reader thread: polls the device while a read waits, takes a pair once it's readable, and reads
    /// into it for the read at the head.</summary>
    private void Serve()
    {
        // The pair for the next request, and its generation, held only from its take to the read.
        FuseBuffers? held = null;
        var heldGeneration = 0;
        try
        {
            while (true)
            {
                bool hasWaiting;
                bool awaitingBuffers;
                lock (_gate)
                {
                    if (IsStopped)
                        return;
                    hasWaiting = _waiting.Count > 0;
                    held = TakeDelivered(out heldGeneration);
                    awaitingBuffers = _awaitingBuffers;
                }

                if (!hasWaiting)
                {
                    // Delivered once the reads it was for had gone: an idle connection holds none.
                    held?.Return(heldGeneration);
                    held = null;
                    Native.WaitReadable(_wake);
                    Drain();
                    continue;
                }

                if (held is null)
                {
                    // The request stays in the device until a pair is delivered, which signals the eventfd.
                    if (awaitingBuffers)
                    {
                        Native.WaitReadable(_wake);
                        Drain();
                        continue;
                    }

                    var (readable, woken) = Native.WaitReadable(_device, _wake);
                    if (woken)
                        Drain();
                    if (!readable || !TryTakeBuffers(out held))
                        continue;
                    heldGeneration = held.Generation;
                }

                var buffers = held;
                held = null;
                ReadIntoHead(buffers, heldGeneration);
            }
        }
        catch (Exception failure) when (failure is IOException or ObjectDisposedException or OutOfMemoryException)
        {
            bool disposed;
            lock (_gate)
                disposed = _disposed;
            if (!disposed)
            {
                Fail(failure switch
                {
                    IOException ioFailure => ioFailure,
                    OutOfMemoryException allocation => AllocationFailed(allocation),
                    _ => new IOException("the FUSE device closed", failure),
                });
            }
        }
        finally
        {
            // Stopped by now, so a pair the pool delivers from now on goes straight back (Deliver).
            held?.Return(heldGeneration);
            FuseBuffers? delivered;
            int generation;
            lock (_gate)
                delivered = TakeDelivered(out generation);
            delivered?.Return(generation);
        }
    }

    /// <summary>Tells the failure a pair of buffers that couldn't be allocated makes of the read that needed it.
    /// </summary>
    private static IOException AllocationFailed(OutOfMemoryException failure) =>
        new("the FUSE buffers for a request couldn't be allocated", failure);

    /// <summary>Takes a pair for the request the device has, or else queues the reader thread for the next one
    /// given back.</summary>
    /// <returns>False when it queued: the pool delivers a pair later.</returns>
    private bool TryTakeBuffers([NotNullWhen(true)] out FuseBuffers? buffers)
    {
        // Noted before it queues, so a pair delivered at once finds the wait.
        lock (_gate)
            _awaitingBuffers = true;
        if (!_pool.TryRentOrWait(_bufferWaiter, out buffers))
            return false;
        lock (_gate)
            _awaitingBuffers = false;
        return true;
    }

    /// <summary>Takes the pair the pool hands the reader thread: kept for it, or given back if the channel has
    /// stopped, and the reader with it.</summary>
    /// <remarks>Called on the thread that gave the pair back.</remarks>
    private void Deliver(FuseBuffers buffers)
    {
        var generation = buffers.Generation;
        bool kept;
        lock (_gate)
        {
            _awaitingBuffers = false;
            kept = !IsStopped && _delivered is null;
            if (kept)
            {
                _delivered = buffers;
                _deliveredGeneration = generation;
            }
        }

        if (kept)
            Wake();
        else
            buffers.Return(generation);
    }

    /// <summary>Takes the pair the pool delivered, if any, and the generation it was delivered at.</summary>
    /// <remarks>Called under <see cref="_gate"/>.</remarks>
    private FuseBuffers? TakeDelivered(out int generation)
    {
        var delivered = _delivered;
        generation = _deliveredGeneration;
        _delivered = null;
        return delivered;
    }

    /// <summary>Reads the next request into <paramref name="buffers"/> for the read at the head of the queue, if
    /// it's there yet.</summary>
    /// <param name="buffers">The pair to read into, which it takes: it hands them to the read with the request, or
    /// else gives them back before it settles any read itself.</param>
    /// <param name="generation">The pair's generation when the reader thread got it.</param>
    private void ReadIntoHead(FuseBuffers buffers, int generation)
    {
        PendingRead? head;
        lock (_gate)
        {
            head = _waiting.First?.Value;
            head?.IsReading = true;
        }
        if (head is null)
        {
            // Every read that waited was settled after the pair was taken: the request stays in the device.
            buffers.Return(generation);
            return;
        }

        DeviceRead outcome;
        var count = 0;
        Exception? failure = null;
        try
        {
            outcome = Native.ReadDevice(_device, buffers.Request, out count);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            outcome = DeviceRead.Empty;
            failure = exception;
        }
        if (outcome is not DeviceRead.Read)
            buffers.Return(generation);

        Exception? settled = null;
        bool done;
        lock (_gate)
        {
            head.IsReading = false;
            if (failure is IOException ioFailure)
                _failure ??= ioFailure;

            // Unless the connection ended, which End settles for every waiting read, the head is settled here: with
            // the request read into it, or when it can't wait on, as each read queued after it is by whoever ended its
            // wait.
            if (outcome is DeviceRead.Empty)
            {
                if (head.CancelRequested)
                    settled = new OperationCanceledException(head.CancellationToken);
                else if (_failure is not null || _disposed || _ended)
                    settled = Settled();
            }
            done = outcome is DeviceRead.Read || (outcome is DeviceRead.Empty && (settled is not null || _ended));
            if (done)
                _waiting.Remove(head.Node);
        }

        switch (outcome)
        {
            case DeviceRead.Ended:
                End();
                break;
            case DeviceRead.Read:
                buffers.RequestLength = count;
                head.Complete(buffers);
                break;
            case DeviceRead.Empty when done && settled is null:
                head.Complete((FuseBuffers?)null);
                break;
            case DeviceRead.Empty when done:
                head.Complete(settled!);
                break;
        }
        if (failure is IOException failed)
            Fail(failed);
    }

    /// <summary>Tells what a read that can't wait any more gets: the failure, a disposed channel's exception, or no
    /// exception once the connection has ended, when the read gets null.</summary>
    /// <remarks>Called under <see cref="_gate"/>.</remarks>
    private Exception? Settled() =>
        _failure ?? (_disposed ? new ObjectDisposedException(nameof(FuseDeviceChannel)) : null);

    /// <summary>Clears the eventfd's count, so the next poll waits again.</summary>
    private void Drain()
    {
        Span<byte> count = stackalloc byte[sizeof(ulong)];
        _ = Native.ReadAvailable(_wake, count);
    }

    /// <summary>Wakes the reader thread, unless the channel is disposed.</summary>
    private void Wake()
    {
        try
        {
            Native.Signal(_wake);
        }
        catch (ObjectDisposedException)
        {
            // Disposed: the reader has stopped, or stops at its next call.
        }
    }

    /// <summary>Notes that the connection is gone, and gives every waiting read null.</summary>
    private void End()
    {
        List<PendingRead> waiting;
        lock (_gate)
        {
            _ended = true;
            waiting = TakeWaiting();
        }
        foreach (var pending in waiting)
            pending.Complete((FuseBuffers?)null);
        Wake();
    }

    /// <summary>Notes that the device failed, and fails every waiting read with <paramref name="failure"/>.</summary>
    private void Fail(IOException failure)
    {
        List<PendingRead> waiting;
        lock (_gate)
        {
            _failure ??= failure;
            waiting = TakeWaiting();
        }
        foreach (var pending in waiting)
            pending.Complete(failure);
        Wake();
    }

    /// <summary>Empties the queue, but for a read the reader is reading into, which it settles itself.</summary>
    /// <remarks>Called under <see cref="_gate"/>.</remarks>
    private List<PendingRead> TakeWaiting()
    {
        List<PendingRead> taken = [];
        var node = _waiting.First;
        while (node is not null)
        {
            var next = node.Next;
            if (!node.Value.IsReading)
            {
                _waiting.Remove(node);
                taken.Add(node.Value);
            }
            node = next;
        }
        return taken;
    }

    /// <summary>Cancels <paramref name="pending"/>: at once if it's queued and not being read into, and otherwise
    /// once the reader is done with it, or before it's queued.</summary>
    private void Cancel(PendingRead pending)
    {
        var completeNow = false;
        lock (_gate)
        {
            if (pending.Node.List is not null && !pending.IsReading)
            {
                _waiting.Remove(pending.Node);
                completeNow = true;
            }
            else
            {
                pending.CancelRequested = true;
            }
        }
        if (completeNow)
            pending.Complete(new OperationCanceledException(pending.CancellationToken));
        else
            Wake();
    }

    /// <summary>Takes back a read whose result was taken, for the next wait.</summary>
    private void Recycle(PendingRead pending)
    {
        lock (_gate)
            _free.Push(pending);
    }

    /// <summary>A read waiting for the reader thread, reused from one wait to the next.</summary>
    private sealed class PendingRead : IValueTaskSource<FuseBuffers?>
    {
        private readonly FuseDeviceChannel _owner;
        private ManualResetValueTaskSourceCore<FuseBuffers?> _core = new() { RunContinuationsAsynchronously = true };
        private CancellationTokenRegistration _registration;

        public PendingRead(FuseDeviceChannel owner)
        {
            _owner = owner;
            Node = new LinkedListNode<PendingRead>(this);
        }

        /// <summary>Gets its place in the queue, in it only while it waits there.</summary>
        public LinkedListNode<PendingRead> Node { get; }

        public CancellationToken CancellationToken { get; private set; }

        /// <summary>Gets the token of this use's result.</summary>
        public short Token => _core.Version;

        /// <summary>Gets or sets whether the reader is reading into it; under the owner's gate.</summary>
        public bool IsReading { get; set; }

        /// <summary>Gets or sets whether a cancellation is waiting for the reader; under the owner's gate.</summary>
        public bool CancelRequested { get; set; }

        /// <summary>Readies it for a read; under the owner's gate.</summary>
        public void Start(CancellationToken cancellationToken)
        {
            CancellationToken = cancellationToken;
            IsReading = false;
            CancelRequested = false;
        }

        public void Register()
        {
            if (CancellationToken.CanBeCanceled)
            {
                _registration = CancellationToken.UnsafeRegister(
                    static state => ((PendingRead)state!).OnCancelled(), this);
            }
        }

        /// <summary>Completes it with the buffers a request was read into, which pass to the caller, or with null
        /// once the connection has ended.</summary>
        public void Complete(FuseBuffers? buffers) => _core.SetResult(buffers);

        public void Complete(Exception failure) => _core.SetException(failure);

        public FuseBuffers? GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                // Waits for a cancellation callback that's running, so none reaches the next use.
                _registration.Dispose();
                _registration = default;
                CancellationToken = default;
                _core.Reset();
                _owner.Recycle(this);
            }
        }

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(
            Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);

        private void OnCancelled() => _owner.Cancel(this);
    }
}
