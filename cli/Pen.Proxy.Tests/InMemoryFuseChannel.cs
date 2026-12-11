using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Pen.Proxy.GitFilter.Fuse;

namespace Pen.Proxy.Tests;

/// <summary>A FUSE channel in memory: tests post requests as the kernel would and wait for the replies.</summary>
internal sealed class InMemoryFuseChannel : IFuseChannel
{
    private readonly Channel<byte[]> _requests = Channel.CreateUnbounded<byte[]>();
    private readonly ConcurrentDictionary<ulong, TaskCompletionSource<byte[]>> _replies = new();
    private readonly ConcurrentDictionary<ulong, byte> _undeliverable = new();
    private readonly ConcurrentDictionary<ulong, (TaskCompletionSource Arrived, Task Release)> _held = new();
    private volatile bool _isBroken;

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

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        while (await _requests.Reader.WaitToReadAsync(cancellationToken))
        {
            if (!_requests.Reader.TryRead(out var request))
                continue;
            Assert.True(request.Length <= buffer.Length, "a request larger than the server's buffer");
            request.CopyTo(buffer);
            return request.Length;
        }
        return 0;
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
