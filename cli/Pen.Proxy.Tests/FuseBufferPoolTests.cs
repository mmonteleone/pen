using System.Runtime.InteropServices;
using System.Text;
using Pen.Proxy.Configuration;
using Pen.Proxy.GitFilter;
using Pen.Proxy.GitFilter.Fuse;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>The FUSE buffers every export shares: allocated as needed up to the cap, held only while a request is
/// answered, handed to waiting requests in turn, and never carrying one request's bytes into another's reply.
/// </summary>
public sealed class FuseBufferPoolTests
{
    private const ulong Root = NodeIds.RootId;
    private const uint ReadOnly = 0;
    private const string Pack = "objects/pack/pack-1.pack";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    // The pool

    [Fact]
    public void AllocatesPairsOnlyAsTheyreNeeded_UpToItsCapacity_AndReusesThem()
    {
        var pool = new FuseBufferPool(2);
        Assert.Equal(0, pool.Created);

        Assert.True(pool.TryRent(out var first));
        Assert.True(pool.TryRent(out var second));
        Assert.False(pool.TryRent(out _));
        Assert.Equal((2, 2), (pool.Created, pool.Rented));
        Assert.NotSame(first.Request, second.Request);
        Assert.NotSame(first.Reply, second.Reply);
        Assert.Equal(FuseServer.RequestBufferSize, first.Request.Length);
        Assert.Equal(FuseServer.ReplyBufferSize, first.Reply.Length);

        first.Return(first.Generation);
        Assert.True(pool.TryRent(out var again));

        Assert.Same(first, again);
        Assert.Equal(2, pool.Created);
    }

    [Fact]
    public void APairGivenBackGoesToTheWaitersInTurn()
    {
        var pool = new FuseBufferPool(1);
        Assert.True(pool.TryRent(out var only));
        List<string> delivered = [];
        FuseBuffers? firstGot = null;
        var first = new FuseBufferWaiter(
            buffers =>
            {
                delivered.Add("first");
                firstGot = buffers;
            },
            _ => Assert.Fail("no allocation failed"));
        var second = new FuseBufferWaiter(
            buffers =>
            {
                delivered.Add("second");
                buffers.Return(buffers.Generation);
            },
            _ => Assert.Fail("no allocation failed"));
        Assert.False(pool.TryRentOrWait(first, out _));
        Assert.False(pool.TryRentOrWait(second, out _));
        Assert.False(pool.TryRent(out _));

        only.Return(only.Generation);
        Assert.Same(only, firstGot);
        Assert.Equal(1, pool.Rented);
        firstGot!.Return(firstGot!.Generation);

        Assert.Equal(["first", "second"], delivered);
        Assert.Equal((1, 0), (pool.Created, pool.Rented));
    }

    [Fact]
    public void APairGivenBackTwiceIsRefused()
    {
        var pool = new FuseBufferPool(1);
        Assert.True(pool.TryRent(out var buffers));
        buffers.RequestLength = 10;
        var generation = buffers.Generation;
        buffers.Return(generation);

        Assert.Throws<InvalidOperationException>(() => buffers.Return(generation));
        Assert.Equal(0, buffers.RequestLength);
        Assert.Equal(0, pool.Rented);
    }

    [Fact]
    public void APairGivenBackByAHolderItWasTakenFromIsRefused_WhileTheNextHolderHasIt()
    {
        var pool = new FuseBufferPool(1);
        Assert.True(pool.TryRent(out var buffers));
        var stale = buffers.Generation;
        FuseBuffers? got = null;
        var waiter = new FuseBufferWaiter(delivered => got = delivered, _ => Assert.Fail("no allocation failed"));
        Assert.False(pool.TryRentOrWait(waiter, out _));
        buffers.Return(stale);
        Assert.Same(buffers, got);
        var current = got!.Generation;
        Assert.NotEqual(stale, current);

        Assert.Throws<InvalidOperationException>(() => buffers.Return(stale));
        Assert.Equal(1, pool.Rented);
        got.Return(current);
        Assert.Equal(0, pool.Rented);

        // Popped from the free stack, it's a new holder's too.
        Assert.True(pool.TryRent(out var again));
        Assert.Throws<InvalidOperationException>(() => again.Return(current));
        again.Return(again.Generation);
    }

    [Fact]
    public void APairThatCantBeAllocatedGivesBackItsSlot()
    {
        var failures = 1;
        var pool = new FuseBufferPool(1)
        {
            Allocate = owner => failures-- > 0 ? throw new OutOfMemoryException() : new FuseBuffers(owner),
        };

        Assert.Throws<OutOfMemoryException>(() => pool.TryRent(out _));
        Assert.Equal((0, 0), (pool.Created, pool.Rented));

        Assert.True(pool.TryRent(out var buffers));
        Assert.Equal((1, 1), (pool.Created, pool.Rented));
        buffers.Return(buffers.Generation);
    }

    [Fact]
    public async Task APairThatCantBeAllocated_FailsTheWaitersQueuedBehindIt_WhenNoPairIsOut()
    {
        using var allocating = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var pool = new FuseBufferPool(1)
        {
            Allocate = _ =>
            {
                allocating.Set();
                proceed.Wait(Cancellation);
                throw new OutOfMemoryException();
            },
        };
        var renting = Task.Run(() => pool.TryRent(out _), Cancellation);
        allocating.Wait(Cancellation);
        OutOfMemoryException? failed = null;
        var waiter = new FuseBufferWaiter(_ => Assert.Fail("no pair to deliver"), failure => failed = failure);

        Assert.False(pool.TryRentOrWait(waiter, out _));
        proceed.Set();

        await Assert.ThrowsAsync<OutOfMemoryException>(() => renting.WaitAsync(Patience, Cancellation));
        Assert.NotNull(failed);
        Assert.Null(waiter.Node.List);
        Assert.Equal((0, 0), (pool.Created, pool.Rented));
    }

    [Fact]
    public async Task APairThatCantBeAllocated_LeavesTheWaitersQueued_WhileAPairIsOutToReachThem()
    {
        using var allocating = new ManualResetEventSlim();
        using var proceed = new ManualResetEventSlim();
        var allocations = 0;
        var pool = new FuseBufferPool(2)
        {
            Allocate = owner =>
            {
                if (Interlocked.Increment(ref allocations) == 1)
                    return new FuseBuffers(owner);
                allocating.Set();
                proceed.Wait(Cancellation);
                throw new OutOfMemoryException();
            },
        };
        Assert.True(pool.TryRent(out var held));
        var renting = Task.Run(() => pool.TryRent(out _), Cancellation);
        allocating.Wait(Cancellation);
        FuseBuffers? got = null;
        var waiter = new FuseBufferWaiter(buffers => got = buffers, _ => Assert.Fail("a pair is out to reach it"));

        Assert.False(pool.TryRentOrWait(waiter, out _));
        proceed.Set();
        await Assert.ThrowsAsync<OutOfMemoryException>(() => renting.WaitAsync(Patience, Cancellation));
        held.Return(held.Generation);

        Assert.Same(held, got);
        Assert.Equal((1, 1), (pool.Created, pool.Rented));
        got!.Return(got.Generation);
    }

    // The servers sharing it

    [Fact]
    public async Task ManyIdleExportsHoldNoBuffers()
    {
        using var t = new TempDir();
        var pool = new FuseBufferPool(new GitFilterOptions());
        List<FuseTestSession> sessions = [];
        try
        {
            for (var i = 0; i < 40; i++)
                sessions.Add(await FuseTestSession.StartAsync(MakeGitDir(t, $"r{i}"), pool: pool));
            foreach (var s in sessions)
                Assert.Equal(0, (await s.LookupAsync(Root, "HEAD")).Error);

            await WaitUntilAsync(() => pool.Rented == 0);
            await Task.Delay(100, Cancellation);

            Assert.Equal(0, pool.Rented);
            Assert.InRange(pool.Created, 1, pool.Capacity);
        }
        finally
        {
            foreach (var s in sessions)
                await s.DisposeAsync();
        }
    }

    [Fact]
    public async Task TheCapHoldsUnderLoadAcrossExports_AndEveryRequestIsAnswered()
    {
        using var t = new TempDir();
        var pool = new FuseBufferPool(3);
        List<FuseTestSession> sessions = [];
        try
        {
            for (var i = 0; i < 6; i++)
                sessions.Add(await FuseTestSession.StartAsync(MakeGitDir(t, $"r{i}"), pool: pool));

            var requests = sessions.SelectMany(s => Enumerable.Range(0, 40).Select(n => (n % 3) switch
            {
                0 => s.LookupAsync(Root, "HEAD"),
                1 => s.GetAttrAsync(Root),
                _ => s.SendAsync(FuseOpcode.Statfs, Root, []),
            }));
            var replies = await Task.WhenAll(requests).WaitAsync(Patience, Cancellation);

            Assert.All(replies, reply => Assert.Equal(0, reply.Error));
            Assert.InRange(pool.Created, 1, 3);
            await WaitUntilAsync(() => pool.Rented == 0);
        }
        finally
        {
            foreach (var s in sessions)
                await s.DisposeAsync();
        }
    }

    [Fact]
    public async Task ARequestWaitsForAPairAnotherExportHolds()
    {
        using var t = new TempDir();
        var pool = new FuseBufferPool(1);
        await using var holder = await FuseTestSession.StartAsync(MakeGitDir(t, "a"), pool: pool);
        await using var waiter = await FuseTestSession.StartAsync(MakeGitDir(t, "b"), pool: pool);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldUnique = holder.NextUnique();
        var held = holder.Channel.HoldReplyTo(heldUnique, proceed.Task);
        var holding = holder.SendAsync(FuseOpcode.Statfs, Root, [], unique: heldUnique);
        await held.WaitAsync(Patience, Cancellation);

        var waiting = waiter.LookupAsync(Root, "HEAD");
        await Task.Delay(200, Cancellation);
        var wasAnswered = waiting.IsCompleted;
        proceed.SetResult();

        Assert.False(wasAnswered);
        Assert.Equal(0, (await holding).Error);
        Assert.Equal(0, (await waiting).Error);
        Assert.Equal(1, pool.Created);
        await WaitUntilAsync(() => pool.Rented == 0);
    }

    [Fact]
    public async Task APairUsedForAnotherExportsRequestNeverCarriesItsBytesIntoAReply()
    {
        using var t = new TempDir();
        var pool = new FuseBufferPool(1);
        var secretDir = MakeGitDir(t, "secret");
        var secret = new string('S', 300_000);
        File.WriteAllText(Path.Combine(secretDir, Pack), secret);
        await using var other = await FuseTestSession.StartAsync(secretDir, pool: pool);
        await using var s = await FuseTestSession.StartAsync(MakeGitDir(t, "plain"), pool: pool);
        other.Channel.MarksStale = false;
        s.Channel.MarksStale = false;

        // The one pair's reply buffer now holds the other export's file.
        var pack = await other.IdOfAsync(Pack);
        var read = await other.ReadAsync(pack, await other.OpenHandleAsync(pack, ReadOnly), 0, 512 * 1024);
        Assert.Equal(secret, Text(read));

        var head = await s.IdOfAsync("HEAD");
        var handle = await s.OpenHandleAsync(head, ReadOnly);
        Assert.Equal("ref: refs/heads/main\n", Text(await s.ReadAsync(head, handle, 0, 65536)));
        Assert.Empty((await s.ReadAsync(head, handle, 4096, 65536)).Body);
        Assert.Equal("s/heads/main\n", Text(await s.ReadAsync(head, handle, 8, 65536)));
        var refs = await s.IdOfAsync("refs");
        Assert.Equal(0, (await s.SendAsync(FuseOpcode.OpenDir, refs, new byte[8])).Error);
        var listing = await s.SendAsync(
            FuseOpcode.ReadDir, refs, FuseTestSession.Bytes(new FuseLayout.ReadIn { Size = 65536 }));
        Assert.Equal([".", "..", "heads"], Names(listing.Body));

        Assert.Equal(1, pool.Created);
    }

    [Fact]
    public async Task AStoppedServerWaitingForAPairLeavesNoneOut_AndThePoolServesOn()
    {
        using var t = new TempDir();
        var pool = new FuseBufferPool(1);
        await using var holder = await FuseTestSession.StartAsync(MakeGitDir(t, "a"), pool: pool);
        var stopped = await FuseTestSession.StartAsync(MakeGitDir(t, "b"), pool: pool);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldUnique = holder.NextUnique();
        var held = holder.Channel.HoldReplyTo(heldUnique, proceed.Task);
        var holding = holder.SendAsync(FuseOpcode.Statfs, Root, [], unique: heldUnique);
        await held.WaitAsync(Patience, Cancellation);
        _ = stopped.Channel.Post(
            FuseTestSession.Request(FuseOpcode.Statfs, Root, [], stopped.NextUnique(), 0, 0));
        await Task.Delay(100, Cancellation);

        await stopped.DisposeAsync();
        proceed.SetResult();

        Assert.Equal(0, (await holding).Error);
        await WaitUntilAsync(() => pool.Rented == 0);
        await using var next = await FuseTestSession.StartAsync(MakeGitDir(t, "c"), pool: pool);
        Assert.Equal(0, (await next.LookupAsync(Root, "HEAD")).Error);
    }

    [Fact]
    public async Task ABrokenConnectionLeavesNoPairOut()
    {
        using var t = new TempDir();
        var pool = new FuseBufferPool(2);
        await using var s = await FuseTestSession.StartAsync(MakeGitDir(t, "a"), pool: pool);

        s.Channel.Break();
        _ = s.Channel.Post(FuseTestSession.Request(FuseOpcode.Statfs, Root, [], s.NextUnique(), 0, 0));

        await Assert.ThrowsAsync<IOException>(() => s.Running.WaitAsync(Patience, Cancellation));
        Assert.Equal(0, pool.Rented);
    }

    /// <summary>Lays out a small git dir: HEAD, a ref, and an object and a pack directory.</summary>
    private static string MakeGitDir(TempDir t, string name)
    {
        var root = t.Sub(name, ".git");
        File.WriteAllText(Path.Combine(root, "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(t.Sub(name, ".git", "refs", "heads"), "main"), "1111\n");
        t.Sub(name, ".git", "objects", "pack");
        return root;
    }

    private static string Text(FuseReply reply)
    {
        Assert.Equal(0, reply.Error);
        return Encoding.ASCII.GetString(reply.Body);
    }

    /// <summary>Reads the names a READDIR reply lists, checking each entry's padding is zeros.</summary>
    private static List<string> Names(byte[] body)
    {
        List<string> names = [];
        var at = 0;
        while (at < body.Length)
        {
            var dirent = MemoryMarshal.Read<FuseLayout.Dirent>(body.AsSpan(at));
            var size = FuseLayout.DirentSize((int)dirent.NameLen);
            var nameEnd = at + FuseLayout.DirentNameOffset + (int)dirent.NameLen;
            names.Add(Encoding.UTF8.GetString(body, at + FuseLayout.DirentNameOffset, (int)dirent.NameLen));
            Assert.All(body[nameEnd..(at + size)], padding => Assert.Equal(0, padding));
            at += size;
        }
        Assert.Equal(body.Length, at);
        return names;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            await Task.Delay(10, Cancellation);
        }
    }
}
