using System.Text;
using Pen.Proxy.Platform;
using Pen.Proxy.Watching;

namespace Pen.Proxy.Tests;

/// <summary>The one queue between a notifier and the watcher's loop: in order, bounded, and what it drops, told.
/// </summary>
public sealed class TreeNoticesTests
{
    private const int Source = 1;

    private readonly ManualTimeProvider _time = new(DateTimeOffset.UnixEpoch);

    /// <summary>Lays out inotify events as one read returns them, each name padded with NULs as the kernel pads it.
    /// </summary>
    internal static byte[] InotifyEvent(int watch, InotifyMask mask, string name) =>
        InotifyRead((watch, mask, Encoding.UTF8.GetBytes(name)));

    internal static byte[] InotifyRead(params (int Watch, InotifyMask Mask, byte[] Name)[] events)
    {
        using var buffer = new MemoryStream();
        Span<byte> header = stackalloc byte[InotifyEvents.HeaderBytes];
        foreach (var (watch, mask, name) in events)
        {
            var padded = name.Length == 0 ? 0 : (name.Length + 1 + 15) / 16 * 16;
            header.Clear();
            BitConverter.TryWriteBytes(header, watch);
            BitConverter.TryWriteBytes(header[4..], (uint)mask);
            BitConverter.TryWriteBytes(header[12..], (uint)padded);
            buffer.Write(header);
            buffer.Write(name);
            buffer.Write(new byte[padded - name.Length]);
        }
        return buffer.ToArray();
    }

    [Fact]
    public void QueuesEachEventOfARead_InOrder_StampedWithWhenItWasRead()
    {
        var notices = NewNotices(capacity: 1024);
        byte[] notUtf8 = [.. "bad"u8, 0xFF];

        notices.Offer(
            Source,
            InotifyRead(
                (3, InotifyMask.Modify, "main.c"u8.ToArray()),
                (4, InotifyMask.Create | InotifyMask.IsDirectory, notUtf8),
                (4, InotifyMask.Ignored, [])),
            queued: 42);

        Assert.True(notices.Pending);
        Assert.Equal(42, notices.OldestQueued());
        Assert.Equal((Source, 3, InotifyMask.Modify, "main.c", 42L), Next(notices));
        Assert.Equal((Source, 4, InotifyMask.Create | InotifyMask.IsDirectory, "bad\\377", 42L), Next(notices));
        Assert.Equal((Source, 4, InotifyMask.Ignored, "", 42L), Next(notices));
        Assert.False(notices.TryRead(out _));
        Assert.Null(notices.OldestQueued());
        Assert.False(notices.TakeLost());
    }

    [Fact]
    public void TakesAQueueOverflowAsChangesLost_QueuingNothingForIt()
    {
        var notices = NewNotices(capacity: 1024);

        notices.Offer(
            Source,
            InotifyRead((-1, InotifyMask.QueueOverflow, []), (5, InotifyMask.Create, "x"u8.ToArray())),
            queued: 7);

        Assert.True(notices.Lost);
        Assert.True(notices.TakeLost());
        Assert.False(notices.Lost);
        Assert.Equal((Source, 5, InotifyMask.Create, "x", 7L), Next(notices));
        Assert.False(notices.Pending);
    }

    [Fact]
    public void DropsWhatDoesntFit_AndSaysSoOnce()
    {
        var notices = NewNotices(capacity: 4);

        for (var i = 0; i < 6; i++)
            notices.Offer(Source, InotifyEvent(1, InotifyMask.Modify, $"f{i}"), queued: i);

        Assert.True(notices.TakeLost());
        Assert.False(notices.TakeLost());
        Assert.Equal(["f0", "f1", "f2", "f3"], Drain(notices).Select(change => change.Name));
    }

    [Fact]
    public void DropsANameLongerThanItHasRoomFor_AndKeepsWhatFits()
    {
        // Four changes, with room for 128 bytes of names.
        var notices = NewNotices(capacity: 4);

        notices.Offer(Source, InotifyEvent(1, InotifyMask.Create, new string('a', 100)), queued: 0);
        notices.Offer(Source, InotifyEvent(1, InotifyMask.Create, new string('b', 100)), queued: 1);
        notices.Offer(Source, InotifyEvent(1, InotifyMask.Create, "c"), queued: 2);

        Assert.True(notices.TakeLost());
        Assert.Equal([new string('a', 100), "c"], Drain(notices).Select(change => change.Name));
    }

    [Fact]
    public void KeepsEveryNameWhole_AsItsRingsWrapAndGrow()
    {
        var notices = NewNotices(capacity: 65536);
        var random = new Random(7);
        var expected = new Queue<string>();
        var serial = 0;

        // Writes run ahead of reads, so both rings wrap, then grow, many times over.
        for (var round = 0; round < 2000; round++)
        {
            for (var write = random.Next(4); write > 0; write--)
            {
                var name = $"{serial++}-" + new string((char)('a' + random.Next(26)), random.Next(1, 255 - 12));
                notices.Offer(Source, InotifyEvent(serial, InotifyMask.Create, name), queued: serial);
                expected.Enqueue(name);
            }
            for (var read = random.Next(3); read > 0 && expected.Count > 0; read--)
                Assert.Equal(expected.Dequeue(), Next(notices).Name);
        }
        while (expected.Count > 0)
            Assert.Equal(expected.Dequeue(), Next(notices).Name);

        Assert.False(notices.TakeLost());
        Assert.False(notices.Pending);
    }

    [Fact]
    public void QueuesAChangeReportedByItsPath_RelativeToTheTree()
    {
        var notices = NewNotices(capacity: 1024);
        _time.Advance(TimeSpan.FromSeconds(1));

        notices.Appeared("/t/src/a");
        notices.Changed("/t/src/a/.git");
        notices.Appeared("/elsewhere/b");
        notices.Appeared("/t");

        var stamp = _time.GetTimestamp();
        Assert.Equal((TreeNotices.ByPath, 0, InotifyMask.Create, "src/a", stamp), Next(notices));
        Assert.Equal((TreeNotices.ByPath, 0, InotifyMask.Modify, "src/a/.git", stamp), Next(notices));
        Assert.False(notices.Pending);
    }

    [Fact]
    public async Task WakesAWaitingLoopForAChange_AChangeLost_OrAFailure()
    {
        var notices = NewNotices(capacity: 1024);
        var cancellation = TestContext.Current.CancellationToken;
        var forever = Timeout.InfiniteTimeSpan;

        var waiting = notices.WaitAsync(forever, cancellation);
        Assert.False(waiting.IsCompleted);
        notices.Offer(Source, InotifyEvent(1, InotifyMask.Create, "a"), queued: 0);
        await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancellation);
        Assert.True(notices.WaitAsync(forever, cancellation).IsCompleted);
        Next(notices);

        waiting = notices.WaitAsync(forever, cancellation);
        notices.Offer(Source, InotifyEvent(-1, InotifyMask.QueueOverflow, ""), queued: 0);
        await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancellation);
        Assert.True(notices.TakeLost());

        waiting = notices.WaitAsync(forever, cancellation);
        notices.Failed(new IOException("read failed"));
        await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(5), cancellation);
        Assert.Equal("read failed", notices.TakeFailure()?.Message);
        Assert.False(notices.WaitAsync(forever, cancellation).IsCompleted);
    }

    [Fact]
    public async Task EndsAWaitWhenItsTimeIsUp_OrItsCancelled()
    {
        var notices = NewNotices(capacity: 1024);

        var waiting = notices.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
        Assert.False(waiting.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(1));
        await waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        using var stopping = new CancellationTokenSource();
        waiting = notices.WaitAsync(Timeout.InfiniteTimeSpan, stopping.Token);
        await stopping.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => waiting.AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.False(notices.Pending);
    }

    private TreeNotices NewNotices(int capacity) => new(new TreeRules("/t", "/t/.git", []), capacity, _time);

    private static (int Source, int Watch, InotifyMask Mask, string Name, long Queued) Next(TreeNotices notices)
    {
        Assert.True(notices.TryRead(out var change));
        return (change.Source, change.Watch, change.Mask, TreePaths.Display(change.Name).Trim('"'), change.Queued);
    }

    private static List<(int Source, int Watch, InotifyMask Mask, string Name, long Queued)> Drain(
        TreeNotices notices)
    {
        List<(int, int, InotifyMask, string, long)> drained = [];
        while (notices.Pending)
            drained.Add(Next(notices));
        return drained;
    }
}
