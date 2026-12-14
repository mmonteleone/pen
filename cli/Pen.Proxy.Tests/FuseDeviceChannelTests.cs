using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pen.Proxy.GitFilter.Fuse;

namespace Pen.Proxy.Tests;

/// <summary>The channel over the FUSE device's descriptor, here a sequenced packet socket, which like /dev/fuse
/// reads one whole message a read (Linux only, as pen-proxy).</summary>
public sealed class FuseDeviceChannelTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly FuseBufferPool _pool = new(4);
    private readonly List<IDisposable> _owned = [];
    private readonly FuseDeviceChannel? _channel;
    private readonly SafeFileHandle? _kernel;

    public FuseDeviceChannelTests()
    {
        if (!OperatingSystem.IsLinux())
            return;
        (_channel, _kernel) = Open(_pool);
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private FuseDeviceChannel Channel => _channel!;

    public void Dispose()
    {
        foreach (var owned in _owned)
            owned.Dispose();
    }

    [Fact]
    public async Task ReadsOneRequestARead()
    {
        SkipUnlessLinux();
        Send("first");
        Send("second request");

        Assert.Equal("first", await ReadAsync());
        Assert.Equal("second request", await ReadAsync());
        await WaitUntilAsync(() => _pool.Rented == 0);
    }

    [Fact]
    public async Task EachWaitingReadGetsARequestOfItsOwn_InBuffersOfItsOwn_AndHoldsNoneWhileItWaits()
    {
        SkipUnlessLinux();
        var reads = Enumerable.Range(0, 4).Select(_ => Channel.ReadAsync(Cancellation).AsTask()).ToArray();
        await Task.Delay(100, Cancellation);
        Assert.All(reads, read => Assert.False(read.IsCompleted));
        Assert.Equal(0, _pool.Rented);

        for (var i = 0; i < reads.Length; i++)
            Send($"request {i}");

        var received = await Task.WhenAll(reads).WaitAsync(Patience, Cancellation);
        Assert.Equal(reads.Length, received.Select(buffers => buffers!.Request).Distinct().Count());
        Assert.Equal(
            ["request 0", "request 1", "request 2", "request 3"],
            received.Select(buffers => Encoding.UTF8.GetString(buffers!.Received.Span)).Order());
        foreach (var buffers in received)
            buffers!.Return(buffers!.Generation);
        await WaitUntilAsync(() => _pool.Rented == 0);
    }

    [Fact]
    public async Task ACancelledWaitEndsAtOnce_AndLosesNoRequest()
    {
        SkipUnlessLinux();
        using var cancel = new CancellationTokenSource();
        var waiting = Channel.ReadAsync(cancel.Token).AsTask();
        await Task.Delay(50, Cancellation);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Patience, Cancellation));
        Send("after");

        Assert.Equal("after", await ReadAsync());
        await WaitUntilAsync(() => _pool.Rented == 0);
    }

    [Fact]
    public async Task ReadsNullOnceTheConnectionIsGone()
    {
        SkipUnlessLinux();
        var waiting = Channel.ReadAsync(Cancellation).AsTask();
        await Task.Delay(50, Cancellation);

        _kernel!.Dispose();

        Assert.Null(await waiting.WaitAsync(Patience, Cancellation));
        Assert.Null(await Channel.ReadAsync(Cancellation));
        await WaitUntilAsync(() => _pool.Rented == 0);
    }

    [Fact]
    public async Task WritesEachReplyWhole()
    {
        SkipUnlessLinux();

        Assert.True(await Channel.WriteAsync("a reply"u8.ToArray()));

        var buffer = new byte[64];
        var read = Read(_kernel!, buffer, buffer.Length);
        Assert.Equal("a reply", Encoding.UTF8.GetString(buffer, 0, (int)read));
    }

    [Fact]
    public async Task DisposingFailsTheReadsStillWaiting()
    {
        SkipUnlessLinux();
        var waiting = Channel.ReadAsync(Cancellation).AsTask();
        await Task.Delay(50, Cancellation);

        Channel.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.WaitAsync(Patience, Cancellation));
        await WaitUntilAsync(() => _pool.Rented == 0);
    }

    [Fact]
    public async Task ManyIdleChannelsOnOnePoolHoldNoBuffers()
    {
        SkipUnlessLinux();
        var pool = new FuseBufferPool(2);
        List<Task<FuseBuffers?>> reads = [];
        for (var i = 0; i < 20; i++)
        {
            var channel = Open(pool).Channel;
            for (var j = 0; j < 4; j++)
                reads.Add(channel.ReadAsync(Cancellation).AsTask());
        }
        await Task.Delay(200, Cancellation);

        Assert.All(reads, read => Assert.False(read.IsCompleted));
        Assert.Equal(0, pool.Rented);
    }

    [Fact]
    public async Task ChannelsSharingASmallPoolUnderLoad_ReadEveryRequestWhole_WithinTheCap()
    {
        SkipUnlessLinux();
        const int Channels = 6;
        const int Requests = 200;
        var pool = new FuseBufferPool(2);
        var opened = Enumerable.Range(0, Channels).Select(_ => Open(pool)).ToList();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var total = new int[1];

        // Four readers a channel, each holding its pair a moment, as a server answering would.
        var readers = opened
            .SelectMany(pair => Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                List<string> received = [];
                while (true)
                {
                    FuseBuffers? buffers;
                    try
                    {
                        buffers = await pair.Channel.ReadAsync(stop.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return received;
                    }

                    Assert.NotNull(buffers);
                    received.Add(Encoding.UTF8.GetString(buffers.Received.Span));
                    await Task.Yield();
                    buffers.Return(buffers.Generation);
                    Interlocked.Increment(ref total[0]);
                }
            })))
            .ToList();
        for (var i = 0; i < Requests; i++)
        {
            for (var channel = 0; channel < Channels; channel++)
                Send(opened[channel].Kernel, $"channel {channel} request {i}");
        }

        await WaitUntilAsync(() => Volatile.Read(ref total[0]) == Channels * Requests);
        await stop.CancelAsync();
        var received = (await Task.WhenAll(readers).WaitAsync(Patience, Cancellation)).SelectMany(list => list);

        var expected = Enumerable.Range(0, Channels)
            .SelectMany(channel => Enumerable.Range(0, Requests).Select(i => $"channel {channel} request {i}"));
        Assert.Equal(expected.Order(), received.Order());
        Assert.InRange(pool.Created, 1, 2);
        await WaitUntilAsync(() => pool.Rented == 0);
    }

    [Fact]
    public async Task ARequestWaitsForAPairWhileEveryPairIsOut_AndIsReadOnceOneIsBack()
    {
        SkipUnlessLinux();
        var pool = new FuseBufferPool(1);
        var (channel, kernel) = Open(pool);
        Assert.True(pool.TryRent(out var taken));

        var waiting = channel.ReadAsync(Cancellation).AsTask();
        Send(kernel, "held up");
        await Task.Delay(200, Cancellation);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, pool.Rented);

        taken.Return(taken.Generation);
        var buffers = await waiting.WaitAsync(Patience, Cancellation);

        Assert.Same(taken, buffers);
        Assert.Equal("held up", Encoding.UTF8.GetString(buffers!.Received.Span));
        buffers.Return(buffers.Generation);
        Assert.Equal(0, pool.Rented);
        Assert.Equal(1, pool.Created);
    }

    [Fact]
    public async Task AReadCancelledWhileItsRequestWaitsForAPair_LeaksNoPair_AndLosesNoRequest()
    {
        SkipUnlessLinux();
        var pool = new FuseBufferPool(1);
        var (channel, kernel) = Open(pool);
        Assert.True(pool.TryRent(out var taken));
        using var cancel = new CancellationTokenSource();
        var waiting = channel.ReadAsync(cancel.Token).AsTask();
        Send(kernel, "kept");
        await Task.Delay(200, Cancellation);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Patience, Cancellation));
        taken.Return(taken.Generation);

        // The reader thread, queued for the pair, gets it with no read to take it, and gives it back.
        await WaitUntilAsync(() => pool.Rented == 0);
        var buffers = await channel.ReadAsync(Cancellation).AsTask().WaitAsync(Patience, Cancellation);
        Assert.Equal("kept", Encoding.UTF8.GetString(buffers!.Received.Span));
        buffers.Return(buffers.Generation);
        Assert.Equal(0, pool.Rented);
    }

    [Fact]
    public async Task DisposingWhileWaitingForAPairLeaksNoPair()
    {
        SkipUnlessLinux();
        var pool = new FuseBufferPool(1);
        var (channel, kernel) = Open(pool);
        Assert.True(pool.TryRent(out var taken));
        var waiting = channel.ReadAsync(Cancellation).AsTask();
        Send(kernel, "never read");
        await Task.Delay(200, Cancellation);

        channel.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.WaitAsync(Patience, Cancellation));
        taken.Return(taken.Generation);

        await WaitUntilAsync(() => pool.Rented == 0);
        Assert.True(pool.TryRent(out var again));
        again.Return(again.Generation);
    }

    [Fact]
    public async Task APairTheReaderTakesAfterItsReadWasCancelled_GoesBack_AndTheRequestStays()
    {
        SkipUnlessLinux();
        using var cancel = new CancellationTokenSource();
        // The reader thread allocates the pair for the request, and the read is cancelled as it does: after the reader
        // saw the read waiting, and before it looks for a read to read into.
        var pool = new FuseBufferPool(2)
        {
            Allocate = owner =>
            {
                if (IsReaderThread)
                    cancel.Cancel();
                return new FuseBuffers(owner);
            },
        };
        var (channel, kernel) = Open(pool);
        var waiting = channel.ReadAsync(cancel.Token).AsTask();
        Assert.True(pool.TryRent(out var taken));
        Send(kernel, "kept");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Patience, Cancellation));
        await WaitUntilAsync(() => pool.Created == 2);
        await WaitUntilAsync(() => pool.Rented == 1);
        taken.Return(taken.Generation);

        var buffers = await channel.ReadAsync(Cancellation).AsTask().WaitAsync(Patience, Cancellation);
        Assert.Equal("kept", Encoding.UTF8.GetString(buffers!.Received.Span));
        buffers.Return(buffers.Generation);
        Assert.Equal(0, pool.Rented);
    }

    [Fact]
    public async Task APairTheReaderCantAllocate_FailsTheChannel()
    {
        SkipUnlessLinux();
        var pool = new FuseBufferPool(2)
        {
            Allocate = owner => IsReaderThread ? throw new OutOfMemoryException() : new FuseBuffers(owner),
        };
        var (channel, kernel) = Open(pool);
        var waiting = channel.ReadAsync(Cancellation).AsTask();
        Assert.True(pool.TryRent(out var taken));
        Send(kernel, "unread");

        var failure = await Assert.ThrowsAsync<IOException>(() => waiting.WaitAsync(Patience, Cancellation));
        Assert.IsType<OutOfMemoryException>(failure.InnerException);
        await Assert.ThrowsAsync<IOException>(() => channel.ReadAsync(Cancellation).AsTask());
        Assert.Equal((1, 1), (pool.Created, pool.Rented));
        taken.Return(taken.Generation);
    }

    [Fact]
    public async Task APairAReadCantAllocate_FailsTheChannel()
    {
        SkipUnlessLinux();
        var pool = new FuseBufferPool(1) { Allocate = _ => throw new OutOfMemoryException() };
        var (channel, _) = Open(pool);

        var failure = await Assert.ThrowsAsync<IOException>(() => channel.ReadAsync(Cancellation).AsTask());

        Assert.IsType<OutOfMemoryException>(failure.InnerException);
        await Assert.ThrowsAsync<IOException>(() => channel.ReadAsync(Cancellation).AsTask());
        Assert.Equal((0, 0), (pool.Created, pool.Rented));
    }

    [Fact]
    public void OpenRefusesADescriptorThatIsntTheFuseDevice()
    {
        SkipUnlessLinux();
        using var file = File.OpenHandle("/dev/null", FileMode.Open, FileAccess.ReadWrite);
        var descriptor = Dup(file);

        var error = Assert.Throws<IOException>(() => FuseDeviceChannel.Open(descriptor, _pool));

        Assert.Contains("isn't open on /dev/fuse", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Gets whether this is a channel's reader thread.</summary>
    private static bool IsReaderThread => Thread.CurrentThread.Name == "git filter FUSE reader";

    private static void SkipUnlessLinux() =>
        Assert.SkipUnless(OperatingSystem.IsLinux(), "pen-proxy's FUSE device is Linux's");

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(10, Cancellation);
        }
    }

    private static void Send(SafeFileHandle kernel, string message)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        Assert.Equal(bytes.Length, (int)Write(kernel, bytes, bytes.Length));
    }

    /// <summary>Opens a channel on a new socket pair, both ends disposed with the test.</summary>
    /// <returns>The channel, and the end the kernel would have.</returns>
    private (FuseDeviceChannel Channel, SafeFileHandle Kernel) Open(FuseBufferPool pool)
    {
        var pair = new int[2];
        Assert.Equal(0, SocketPair(1, 5, 0, pair));
        var kernel = new SafeFileHandle(pair[1], ownsHandle: true);
        var channel = new FuseDeviceChannel(new SafeFileHandle(pair[0], ownsHandle: true), pool);
        _owned.Add(channel);
        _owned.Add(kernel);
        return (channel, kernel);
    }

    private void Send(string message) => Send(_kernel!, message);

    private async Task<string> ReadAsync()
    {
        var buffers = await Channel.ReadAsync(Cancellation).AsTask().WaitAsync(Patience, Cancellation);
        Assert.NotNull(buffers);
        var request = Encoding.UTF8.GetString(buffers.Received.Span);
        buffers.Return(buffers.Generation);
        return request;
    }

    [DllImport("libc", EntryPoint = "socketpair", SetLastError = true)]
    private static extern int SocketPair(int domain, int type, int protocol, int[] descriptors);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint Read(SafeFileHandle fd, byte[] buffer, nint count);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern nint Write(SafeFileHandle fd, byte[] buffer, nint count);

    [DllImport("libc", EntryPoint = "dup", SetLastError = true)]
    private static extern int Dup(SafeFileHandle fd);
}
