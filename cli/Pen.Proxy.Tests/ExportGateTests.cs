using Pen.Proxy.GitFilter;

namespace Pen.Proxy.Tests;

public class ExportGateTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SharedHoldersRunTogether()
    {
        var gate = new ExportGate();

        using var first = await gate.SharedAsync().AsTask().WaitAsync(Timeout, Cancel);
        using var second = await gate.SharedAsync().AsTask().WaitAsync(Timeout, Cancel);
    }

    [Fact]
    public async Task AnExclusiveTakerWaitsForEverySharedHolder()
    {
        var gate = new ExportGate();
        var first = await gate.SharedAsync();
        var second = await gate.SharedAsync();

        var exclusive = gate.ExclusiveAsync().AsTask();
        first.Dispose();
        await Task.Delay(50, Cancel);
        Assert.False(exclusive.IsCompleted);

        second.Dispose();
        using var held = await exclusive.WaitAsync(Timeout, Cancel);
    }

    [Fact]
    public async Task AWaitingExclusiveTakerHoldsBackNewSharedOnes_WhichGoFirstOnceItReleases()
    {
        var gate = new ExportGate();
        var reader = await gate.SharedAsync();
        var writer = gate.ExclusiveAsync().AsTask();

        var lateReader = gate.SharedAsync().AsTask();
        await Task.Delay(50, Cancel);
        Assert.False(lateReader.IsCompleted);

        reader.Dispose();
        var held = await writer.WaitAsync(Timeout, Cancel);
        var nextWriter = gate.ExclusiveAsync().AsTask();
        held.Dispose();
        using (await lateReader.WaitAsync(Timeout, Cancel))
        {
            await Task.Delay(50, Cancel);
            Assert.False(nextWriter.IsCompleted);
        }

        using var last = await nextWriter.WaitAsync(Timeout, Cancel);
    }

    [Fact]
    public async Task ExclusiveHoldersRunAlone()
    {
        var gate = new ExportGate();
        var shared = 0;
        var exclusive = 0;
        var overlaps = 0;

        async Task WorkAsync(int seed)
        {
            var random = new Random(seed);
            for (var round = 0; round < 300; round++)
            {
                if (random.Next(8) == 0)
                {
                    using (await gate.ExclusiveAsync())
                    {
                        if (Interlocked.Increment(ref exclusive) != 1 || Volatile.Read(ref shared) != 0)
                            Interlocked.Increment(ref overlaps);
                        await Task.Yield();
                        Interlocked.Decrement(ref exclusive);
                    }
                }
                else
                {
                    using (await gate.SharedAsync())
                    {
                        Interlocked.Increment(ref shared);
                        if (Volatile.Read(ref exclusive) != 0)
                            Interlocked.Increment(ref overlaps);
                        await Task.Yield();
                        Interlocked.Decrement(ref shared);
                    }
                }
            }
        }

        await Task.WhenAll(Enumerable.Range(0, 32).Select(seed => Task.Run(() => WorkAsync(seed), Cancel)))
            .WaitAsync(Timeout, Cancel);

        Assert.Equal(0, overlaps);
    }
}
