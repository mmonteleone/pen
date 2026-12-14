using Microsoft.Win32.SafeHandles;
using Pen.Proxy.GitFilter;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class WriteDescriptorsTests
{
    private static SafeFileHandle OpenNew(TempDir t, string name) =>
        File.OpenHandle(Path.Combine(t.Path, name), FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);

    private const int Capacity = 8;

    private static WriteDescriptors NewCache(TimeProvider time) => new(time, Capacity, TimeSpan.FromSeconds(1));

    /// <summary>A descriptor that closes nothing real, for filling the cache.</summary>
    private static SafeFileHandle Dummy(int i) => new(new IntPtr(100_000 + i), ownsHandle: false);

    [Fact]
    public void TheSweeperClosesADescriptorIdleForASecond()
    {
        using var t = new TempDir();
        var time = new ManualTime();
        using var cache = NewCache(time);
        var handle = OpenNew(t, "tmp_obj_1");
        Assert.True(cache.TryAdd(7, handle));

        time.Advance(TimeSpan.FromMilliseconds(900));
        Assert.Equal(1, cache.Count);
        Assert.False(handle.IsClosed);

        time.Advance(TimeSpan.FromMilliseconds(600));
        Assert.Equal(0, cache.Count);
        Assert.True(handle.IsClosed);
        Assert.False(cache.TryLease(7, out _));
    }

    [Fact]
    public void UsingADescriptorKeepsItOpen()
    {
        using var t = new TempDir();
        var time = new ManualTime();
        using var cache = NewCache(time);
        var handle = OpenNew(t, "tmp_obj_1");
        cache.TryAdd(7, handle);

        time.Advance(TimeSpan.FromMilliseconds(900));
        Assert.True(cache.TryLease(7, out var lease));
        Assert.Same(handle, lease.Handle);
        lease.Dispose();
        time.Advance(TimeSpan.FromMilliseconds(900));
        Assert.False(handle.IsClosed);

        time.Advance(TimeSpan.FromMilliseconds(600));
        Assert.True(handle.IsClosed);
    }

    [Fact]
    public void ALeasedDescriptorIsntClosedUnderTheLease()
    {
        using var t = new TempDir();
        var time = new ManualTime();
        using var cache = NewCache(time);
        var handle = OpenNew(t, "tmp_obj_1");
        cache.TryAdd(7, handle);
        Assert.True(cache.TryLease(7, out var lease));

        time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(handle.IsClosed);
        cache.Close(7);
        Assert.Equal(0, cache.Count);
        Assert.False(handle.IsClosed);
        Assert.False(cache.TryLease(7, out _));

        lease.Dispose();
        Assert.True(handle.IsClosed);
    }

    [Fact]
    public void ClosingAnUnleasedDescriptorClosesItAtOnce()
    {
        using var t = new TempDir();
        var time = new ManualTime();
        using var cache = NewCache(time);
        var handle = OpenNew(t, "tmp_obj_1");
        cache.TryAdd(7, handle);

        cache.Close(7);
        cache.Close(8);

        Assert.True(handle.IsClosed);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void AFullCacheKeepsNoMore()
    {
        var time = new ManualTime();
        using var cache = NewCache(time);
        for (var i = 0; i < Capacity; i++)
            Assert.True(cache.TryAdd((ulong)i, Dummy(i)));

        using var extra = Dummy(-1);
        Assert.False(cache.TryAdd(99_999, extra));
        Assert.False(cache.TryAdd(0, extra));
        Assert.Equal(Capacity, cache.Count);
    }

    [Fact]
    public void DisposingStopsTheSweeperAndClosesEverything()
    {
        using var t = new TempDir();
        var time = new ManualTime();
        var cache = NewCache(time);
        var handle = OpenNew(t, "tmp_obj_1");
        cache.TryAdd(7, handle);

        cache.Dispose();

        Assert.True(handle.IsClosed);
        Assert.Equal(0, time.ActiveTimers);
    }

    /// <summary>A clock and timers that move only when told to.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private long _ticks;

        public int ActiveTimers => _timers.Count;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _ticks;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_ticks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            _timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        /// <summary>Moves the clock on, firing each timer as its time comes.</summary>
        public void Advance(TimeSpan by)
        {
            var end = _ticks + by.Ticks;
            while (_timers.Where(timer => timer.Due <= end).MinBy(timer => timer.Due) is { } next)
            {
                _ticks = Math.Max(_ticks, next.Due);
                next.Fire();
            }

            _ticks = end;
        }

        private sealed class ManualTimer(ManualTime time, TimerCallback callback, object? state) : ITimer
        {
            public long Due { get; private set; } = long.MaxValue;

            private long Period { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : time._ticks + dueTime.Ticks;
                Period = period == Timeout.InfiniteTimeSpan ? 0 : period.Ticks;
                return true;
            }

            public void Fire()
            {
                Due = Period > 0 ? Due + Period : long.MaxValue;
                callback(state);
            }

            public void Dispose()
            {
                Due = long.MaxValue;
                time._timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
