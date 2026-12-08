using Pen.Proxy.Egress;

namespace Pen.Proxy.Tests;

public class IdleWatchTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    private readonly ManualTimeProvider _time = new(DateTimeOffset.UnixEpoch);

    [Fact]
    public void CancelsOnceNothingHappensForTheLimit()
    {
        using var watch = new IdleWatch(Limit, _time, CancellationToken.None);

        _time.Advance(Limit - TimeSpan.FromTicks(1));
        Assert.False(watch.Token.IsCancellationRequested);

        _time.Advance(TimeSpan.FromTicks(1));
        Assert.True(watch.Token.IsCancellationRequested);
    }

    [Fact]
    public void ActivityStartsTheLimitAgain()
    {
        using var watch = new IdleWatch(Limit, _time, CancellationToken.None);

        _time.Advance(TimeSpan.FromSeconds(6));
        watch.Touch();
        _time.Advance(TimeSpan.FromSeconds(6));
        Assert.False(watch.Token.IsCancellationRequested);
        watch.Touch();
        _time.Advance(TimeSpan.FromSeconds(9));
        Assert.False(watch.Token.IsCancellationRequested);

        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(watch.Token.IsCancellationRequested);
    }

    [Fact]
    public void CancelsWhenAborted()
    {
        using var watch = new IdleWatch(Limit, _time, CancellationToken.None);

        watch.Abort();

        Assert.True(watch.Token.IsCancellationRequested);
    }

    [Fact]
    public void CancelsWhenTheServerStops()
    {
        using var stopping = new CancellationTokenSource();
        using var watch = new IdleWatch(Limit, _time, stopping.Token);

        stopping.Cancel();

        Assert.True(watch.Token.IsCancellationRequested);
    }

    [Fact]
    public void StopsWatchingOnceDisposed()
    {
        var watch = new IdleWatch(Limit, _time, CancellationToken.None);

        watch.Dispose();

        _time.Advance(Limit * 2);
    }
}
