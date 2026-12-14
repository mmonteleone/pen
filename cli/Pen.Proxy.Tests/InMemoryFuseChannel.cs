using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Pen.Proxy.Configuration;
using Pen.Proxy.GitFilter.Fuse;

namespace Pen.Proxy.Tests;

/// <summary>A FUSE channel in memory: tests post requests as the kernel would and wait for the replies.</summary>
/// <remarks>
/// Like the device's channel, it takes a pair of buffers from its pool only once a request is there, waiting for one
/// while every pair is out. Unless told not to (<see cref="MarksStale"/>), before it hands a pair over it fills all
/// but the request with <see cref="Stale"/>, as though an earlier request or reply had left it there, so a reply
/// carrying bytes not written for it shows them.
/// </remarks>
/// <param name="pool">The pool to take buffers from, or null for one of its own with the default capacity.</param>
internal sealed class InMemoryFuseChannel(FuseBufferPool? pool = null) : IFuseChannel
{
    /// <summary>What a pair holds where nothing was written for the request at hand.</summary>
    public const byte Stale = 0xA5;

    private readonly Channel<byte[]> _requests = Channel.CreateUnbounded<byte[]>();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<byte[]>> _replies = new();
    private readonly ConcurrentDictionary<ulong, byte> _undeliverable = new();
    private readonly ConcurrentDictionary<ulong, (TaskCompletionSource Arrived, Task Release)> _held = new();
    private volatile bool _isBroken;

    /// <summary>Gets the pool it reads requests into.</summary>
    public FuseBufferPool Pool { get; } = pool ?? new FuseBufferPool(new GitFilterOptions());

    /// <summary>Gets or sets whether a pair handed over is filled with <see cref="Stale"/> past the request, or left
    /// with whatever the requests and replies before left in it.</summary>
    public bool MarksStale { get; set; } = true;

    /// <summary>Posts a request, and gets a task for its reply.</summary>
    public Task<byte[]> Post(byte[] request)
    {
        var unique = MemoryMarshal.Read<FuseLayout.InHeader>(request).Unique;
        var reply = _replies.GetOrAdd(unique, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        Assert.True(_requests.Writer.TryWrite(request));
        return reply.Task;
    }

    /// <summary>Makes the reply to a request undeliverable, as for one the kernel no longer waits for.</summary>
    public void RefuseReplyTo(ulong unique) => _undeliverable[unique] = 0;

    /// <summary>Holds the server's write of the reply to a request until a task completes.</summary>
    /// <returns>A task that completes once the server is writing the reply.</returns>
    public Task HoldReplyTo(ulong unique, Task release)
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _held[unique] = (arrived, release);
        return arrived.Task;
    }

    /// <summary>Ends the requests, as an unmount does: each reader then reads 0.</summary>
    public void Unmount() => _requests.Writer.TryComplete();

    /// <summary>Makes every reply fail from now on, as a broken connection would.</summary>
    public void Break() => _isBroken = true;

    public async ValueTask<FuseBuffers?> ReadAsync(CancellationToken cancellationToken)
    {
        while (await _requests.Reader.WaitToReadAsync(cancellationToken))
        {
            var buffers = await RentAsync(cancellationToken);
            if (!_requests.Reader.TryRead(out var request))
            {
                // Another reader took it.
                buffers.Return(buffers.Generation);
                continue;
            }

            if (request.Length > buffers.Request.Length)
            {
                buffers.Return(buffers.Generation);
                Assert.Fail("a request larger than the server's buffer");
            }
            request.CopyTo(buffers.Request, 0);
            if (MarksStale)
            {
                buffers.Request.AsSpan(request.Length).Fill(Stale);
                buffers.Reply.AsSpan().Fill(Stale);
            }
            buffers.RequestLength = request.Length;
            return buffers;
        }
        return null;
    }

    /// <summary>Takes a pair from the pool, waiting while every pair is out.</summary>
    private async Task<FuseBuffers> RentAsync(CancellationToken cancellationToken)
    {
        var delivered = new TaskCompletionSource<FuseBuffers>(TaskCreationOptions.RunContinuationsAsynchronously);
        // A pair delivered after the wait was cancelled goes back, and on to the next waiter.
        var waiter = new FuseBufferWaiter(
            buffers =>
            {
                if (!delivered.TrySetResult(buffers))
                    buffers.Return(buffers.Generation);
            },
            failure => delivered.TrySetException(failure));
        if (Pool.TryRentOrWait(waiter, out var buffers))
            return buffers;
        await using (cancellationToken.Register(() => delivered.TrySetCanceled(cancellationToken)))
            return await delivered.Task;
    }

    public async ValueTask<bool> WriteAsync(ReadOnlyMemory<byte> reply)
    {
        if (_isBroken)
            throw new IOException("the connection is gone");
        var header = MemoryMarshal.Read<FuseLayout.OutHeader>(reply.Span);
        if (_held.TryRemove(header.Unique, out var held))
        {
            held.Arrived.SetResult();
            await held.Release;
        }

        Assert.Equal((uint)reply.Length, header.Length);
        var waiting = _replies.GetOrAdd(header.Unique, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (_undeliverable.ContainsKey(header.Unique))
        {
            waiting.TrySetResult(reply.ToArray());
            return false;
        }

        Assert.True(waiting.TrySetResult(reply.ToArray()), $"a second reply to request {header.Unique}");
        return true;
    }
}
