using Pen.Proxy.GitFilter;

namespace Pen.Proxy.Tests;

public sealed class SnapshotBudgetTests
{
    [Fact]
    public void ATakeThatDoesntFitTakesNothing_AndRoomGivenBackCanBeTakenAgain()
    {
        var budget = new SnapshotBudget(100);

        Assert.True(budget.TryTake(60));
        Assert.False(budget.TryTake(41));
        Assert.Equal(60, budget.Used);
        Assert.True(budget.TryTake(40));
        budget.Release(60);
        Assert.True(budget.TryTake(60));
        Assert.Equal(100, budget.Used);
    }

    [Fact]
    public void TakesRacingFromManyThreadsNeverTakeMoreThanTheBound()
    {
        const long size = 7;
        var budget = new SnapshotBudget(1000);
        var taken = 0L;
        var overBound = 0;
        using var start = new Barrier(8);

        Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
        {
            start.SignalAndWait();
            for (var i = 0; i < 20_000; i++)
            {
                if (!budget.TryTake(size))
                    continue;
                Interlocked.Add(ref taken, size);
                if (budget.Used > budget.MaxBytes)
                    Interlocked.Increment(ref overBound);
                if (i % 3 != 0)
                {
                    budget.Release(size);
                    Interlocked.Add(ref taken, -size);
                }
            }
        });

        Assert.Equal(0, overBound);
        Assert.Equal(Interlocked.Read(ref taken), budget.Used);
        Assert.Equal(1000 / size * size, budget.Used);
    }
}
