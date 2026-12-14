namespace Pen.Tests;

public class PauseHoldsTests
{
    [Fact]
    public void AContainerIsPausedOnce_AndUnpausedOnlyOnceNoHolderHoldsIt()
    {
        var holds = new PauseHolds();
        object first = new(), second = new();
        List<string> calls = [];

        Assert.Null(holds.Hold(first, "agent", container => { calls.Add($"pause {container}"); return null; }));
        Assert.Null(holds.Hold(second, "agent", container => { calls.Add($"pause {container}"); return null; }));
        Assert.True(holds.Release(first, "agent", container => { calls.Add($"unpause {container}"); return true; }));
        Assert.True(holds.AnyHeld);
        Assert.True(holds.Release(second, "agent", container => { calls.Add($"unpause {container}"); return true; }));

        Assert.False(holds.AnyHeld);
        Assert.Equal(["pause agent", "unpause agent"], calls);
    }

    [Fact]
    public void AFailedPauseHoldsNothing_AndAFailedUnpauseKeepsTheHold()
    {
        var holds = new PauseHolds();
        object holder = new();

        Assert.Equal("refused", holds.Hold(holder, "dind", _ => "refused"));
        Assert.False(holds.AnyHeld);
        Assert.Null(holds.Hold(holder, "dind", _ => null));
        Assert.False(holds.Release(holder, "dind", _ => false));
        Assert.True(holds.AnyHeld);
        holds.Drop(holder, "dind");
        Assert.False(holds.AnyHeld);
    }

    [Fact]
    public void TheMarkerIsThereFromBeforeAPauseUntilNoHolderHoldsAnything()
    {
        using var t = new TempDir();
        var marker = Path.Combine(t.Path, "proxy-paused");
        var holds = new PauseHolds(marker);
        object first = new(), second = new();

        Assert.Equal("refused", holds.Hold(first, "agent", _ => File.Exists(marker) ? "refused" : "no marker"));
        Assert.False(File.Exists(marker));
        Assert.Null(holds.Hold(first, "agent", _ => null));
        Assert.Null(holds.Hold(second, "dind", _ => null));
        Assert.True(holds.Release(first, "agent", _ => true));
        // The other check still holds dind paused.
        Assert.True(File.Exists(marker));
        holds.Drop(second, "dind");

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void StopsAndRemountsAreCountedForTheSession()
    {
        var holds = new PauseHolds();

        Assert.Equal(1, holds.CountStop());
        Assert.Equal(2, holds.CountStop());
        Assert.Equal(2, holds.Stops);
        Assert.Equal(1, holds.CountRemount());
    }
}
