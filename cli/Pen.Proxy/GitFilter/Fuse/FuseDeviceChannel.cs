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
/// The device reads 0 bytes or fails with ENODEV once the connection is gone (the file system unmounted, or its mount
/// namespace gone with the target's processes), and from then on every read returns 0. A reply the kernel no longer
/// waits for (ENOENT) writes as false. Any other failure fails the read or write, and every read after it.
/// </para>
/// </remarks>
internal sealed class FuseDeviceChannel : IFuseChannel, IDisposable
{
    private readonly SafeFileHandle _device;
    private readonly SafeFileHandle _wake;
    private readonly Lock _gate = new();
    private readonly LinkedList<PendingRead> _waiting = new();
    private readonly Stack<PendingRead> _free = new();

    // Each under _gate.
    private bool _ended;
    private Exception? _failure;
    private bool _disposed;

    /// <summary>Serves a FUSE device on <paramref name="device"/>, which it owns from now on.</summary>
    /// <param name="device">A descriptor that reads one whole message at a time: /dev/fuse, or in tests a sequenced
    /// packet socket. It's made non-blocking and closed on exec.</param>
    /// <exception cref="IOException">The descriptor's flags can't be set, or the reader's eventfd can't be opened.
    /// </exception>
    internal FuseDeviceChannel(SafeFileHandle device)
    {
        Native.MakeNonBlockingAndCloseOnExec(device);
        _device = device;
        _wake = Native.OpenEventFd();
        new Thread(Serve) { IsBackground = true, Name = "git filter FUSE reader" }.Start();
    }

    /// <summary>Serves the FUSE device open on the inherited descriptor <paramref name="descriptor"/>.</summary>
    /// <param name="descriptor">The descriptor, which the channel owns from now on, and closes if it fails.</param>
    /// <returns>The channel.</returns>
    /// <exception cref="IOException">The descriptor isn't open on /dev/fuse to read and write, or can't be set up.
    /// </exception>
    public static FuseDeviceChannel Open(int descriptor)
    {
        var device = new SafeFileHandle(descriptor, ownsHandle: true);
        try
        {
            if (!Native.IsFuseDevice(device))
                throw new IOException($"descriptor {descriptor} isn't open on /dev/fuse to read and write");
            return new FuseDeviceChannel(device);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(cancellationToken);
        lock (_gate)
        {
            if (_failure is { } failure)
                return ValueTask.FromException<int>(failure);
            if (_ended)
                return ValueTask.FromResult(0);
            ObjectDisposedException.ThrowIf(_disposed, this);
        }

        // A request that's already there is read on this thread.
        try
        {
            switch (Native.ReadDevice(_device, buffer.Span, out var count))
            {
                case DeviceRead.Read:
                    return ValueTask.FromResult(count);
                case DeviceRead.Ended:
                    End();
                    return ValueTask.FromResult(0);
            }
        }
        catch (IOException failure)
        {
            Fail(failure);
            return ValueTask.FromException<int>(failure);
        }

        return Wait(buffer, cancellationToken);
    }

    public ValueTask<bool> WriteAsync(ReadOnlyMemory<byte> reply) =>
        ValueTask.FromResult(Native.WriteDevice(_device, reply.Span));

    /// <summary>Stops the reader and closes the device; reads still waiting fail.</summary>
    public void Dispose()
    {
        List<PendingRead> waiting;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            waiting = TakeWaiting();
        }
        foreach (var pending in waiting)
            pending.Complete(new ObjectDisposedException(nameof(FuseDeviceChannel)));
        Wake();
        // Each closes once a call the reader is in returns; the reader stops at its next.
        _device.Dispose();
        _wake.Dispose();
    }

    /// <summary>Queues a read for the reader thread.</summary>
    private ValueTask<int> Wait(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        PendingRead pending;
        lock (_gate)
        {
            pending = _free.Count > 0 ? _free.Pop() : new PendingRead(this);
            pending.Start(buffer, cancellationToken);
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
            pending.Complete(0);
        else
            pending.Complete(settled);
        return new ValueTask<int>(pending, token);
    }

    /// <summary>The reader thread: polls the device while a read waits, and reads into the read at the head.
    /// </summary>
    private void Serve()
    {
        try
        {
            while (true)
            {
                bool hasWaiting;
                lock (_gate)
                {
                    if (_disposed || _ended || _failure is not null)
                        return;
                    hasWaiting = _waiting.Count > 0;
                }

                if (!hasWaiting)
                {
                    Native.WaitReadable(_wake);
                    Drain();
                    continue;
                }

                var (readable, woken) = Native.WaitReadable(_device, _wake);
                if (woken)
                    Drain();
                if (readable)
                    ReadIntoHead();
            }
        }
        catch (Exception failure) when (failure is IOException or ObjectDisposedException)
        {
            bool disposed;
            lock (_gate)
                disposed = _disposed;
            if (!disposed)
                Fail(failure as IOException ?? new IOException("the FUSE device closed", failure));
        }
    }

    /// <summary>Reads the next request into the read at the head of the queue, if it's there yet.</summary>
    private void ReadIntoHead()
    {
        PendingRead? head;
        lock (_gate)
        {
            head = _waiting.First?.Value;
            if (head is null)
                return;
            head.IsReading = true;
        }

        DeviceRead outcome;
        var count = 0;
        Exception? failure = null;
        try
        {
            outcome = Native.ReadDevice(_device, head.Buffer.Span, out count);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            outcome = DeviceRead.Empty;
            failure = exception;
        }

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
                head.Complete(count);
                break;
            case DeviceRead.Empty when done && settled is null:
                head.Complete(0);
                break;
            case DeviceRead.Empty when done:
                head.Complete(settled!);
                break;
        }
        if (failure is IOException failed)
            Fail(failed);
    }

    /// <summary>Tells what a read that can't wait any more gets: the failure, a disposed channel's exception, or null
    /// for 0 once the connection has ended.</summary>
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

    /// <summary>Notes that the connection is gone, and gives every waiting read 0.</summary>
    private void End()
    {
        List<PendingRead> waiting;
        lock (_gate)
        {
            _ended = true;
            waiting = TakeWaiting();
        }
        foreach (var pending in waiting)
            pending.Complete(0);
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
    private sealed class PendingRead : IValueTaskSource<int>
    {
        private readonly FuseDeviceChannel _owner;
        private ManualResetValueTaskSourceCore<int> _core = new() { RunContinuationsAsynchronously = true };
        private CancellationTokenRegistration _registration;

        public PendingRead(FuseDeviceChannel owner)
        {
            _owner = owner;
            Node = new LinkedListNode<PendingRead>(this);
        }

        /// <summary>Gets its place in the queue, in it only while it waits there.</summary>
        public LinkedListNode<PendingRead> Node { get; }

        public Memory<byte> Buffer { get; private set; }

        public CancellationToken CancellationToken { get; private set; }

        /// <summary>Gets the token of this use's result.</summary>
        public short Token => _core.Version;

        /// <summary>Gets or sets whether the reader is reading into it; under the owner's gate.</summary>
        public bool IsReading { get; set; }

        /// <summary>Gets or sets whether a cancellation is waiting for the reader; under the owner's gate.</summary>
        public bool CancelRequested { get; set; }

        /// <summary>Readies it for a read into <paramref name="buffer"/>; under the owner's gate.</summary>
        public void Start(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            Buffer = buffer;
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

        public void Complete(int count) => _core.SetResult(count);

        public void Complete(Exception failure) => _core.SetException(failure);

        public int GetResult(short token)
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
                Buffer = default;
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
