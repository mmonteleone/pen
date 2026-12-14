using Pen.Proxy.GitFilter;

namespace Pen.Proxy.Tests;

public class PathLocksTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>Finds a path other than <paramref name="path"/> in the same stripe.</summary>
    private static string SameStripeAs(string path)
    {
        for (var i = 0; ; i++)
        {
            var other = $"/export/other-{i}";
            if (PathLocks.StripeOf(other) == PathLocks.StripeOf(path))
                return other;
        }
    }

    [Fact]
    public async Task ASecondTakerWaitsForTheFirstToRelease()
    {
        var locks = new PathLocks();
        var held = await locks.LockAsync("/export/a");

        var waiting = locks.LockAsync("/export/b", "/export/a").AsTask();
        await Task.Delay(50, Cancel);
        Assert.False(waiting.IsCompleted);

        held.Dispose();
        using var second = await waiting.WaitAsync(Timeout, Cancel);
    }

    [Fact]
    public async Task PathsSharingAStripeTakeItOnce()
    {
        var locks = new PathLocks();
        var path = "/export/a";

        using (await locks.LockAsync(path, path, path).AsTask().WaitAsync(Timeout, Cancel))
        {
        }

        using (await locks.LockAsync(path, SameStripeAs(path)).AsTask().WaitAsync(Timeout, Cancel))
        {
        }

        using var again = await locks.LockAsync(path).AsTask().WaitAsync(Timeout, Cancel);
    }

    [Fact]
    public async Task OverlappingPairsAndTriplesTakenAtOnceDontDeadlock_AndExcludeEachOther()
    {
        var locks = new PathLocks();
        string[] paths = [.. Enumerable.Range(0, 12).Select(i => $"/export/p{i}")];
        var counts = new int[paths.Length];
        var inside = new int[paths.Length];
        var overlaps = 0;

        async Task WorkAsync(int seed)
        {
            var random = new Random(seed);
            for (var round = 0; round < 200; round++)
            {
                var chosen = Enumerable.Range(0, random.Next(1, 4)).Select(_ => random.Next(paths.Length)).ToArray();
                var held = chosen.Length switch
                {
                    1 => await locks.LockAsync(paths[chosen[0]]),
                    2 => await locks.LockAsync(paths[chosen[0]], paths[chosen[1]]),
                    _ => await locks.LockAsync(paths[chosen[0]], paths[chosen[1]], paths[chosen[2]]),
                };
                using (held)
                {
                    foreach (var index in chosen.Distinct())
                    {
                        if (Interlocked.Increment(ref inside[index]) != 1)
                            Interlocked.Increment(ref overlaps);
                    }

                    foreach (var index in chosen.Distinct())
                    {
                        var before = counts[index];
                        await Task.Yield();
                        counts[index] = before + 1;
                    }

                    foreach (var index in chosen.Distinct())
                        Interlocked.Decrement(ref inside[index]);
                }
            }
        }

        var workers = Enumerable.Range(0, 64).Select(seed => Task.Run(() => WorkAsync(seed)));
        await Task.WhenAll(workers).WaitAsync(Timeout, Cancel);

        Assert.Equal(0, overlaps);
        var expected = new int[paths.Length];
        for (var seed = 0; seed < 64; seed++)
        {
            var random = new Random(seed);
            for (var round = 0; round < 200; round++)
            {
                var chosen = Enumerable.Range(0, random.Next(1, 4)).Select(_ => random.Next(paths.Length)).ToArray();
                foreach (var index in chosen.Distinct())
                    expected[index]++;
            }
        }

        Assert.Equal(expected, counts);
    }
}
