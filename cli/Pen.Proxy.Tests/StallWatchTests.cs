using Microsoft.Extensions.Logging;
using Pen.Proxy.Health;

namespace Pen.Proxy.Tests;

/// <summary>The count of times pen-proxy was held up, on a clock the test moves: <see cref="ManualTimeProvider.Jump"/>
/// moves it as a process that was stopped sees it, with no beat on the way.</summary>
public sealed class StallWatchTests : IDisposable
{
    private readonly ManualTimeProvider _time = new(DateTimeOffset.UnixEpoch);
    private readonly RecordingLoggerProvider _log = new(typeof(StallWatch).FullName!);
    private readonly ILoggerFactory _loggers;
    private readonly StallWatch _watch;

    public StallWatchTests()
    {
        _loggers = LoggerFactory.Create(logging => logging.AddProvider(_log));
        _watch = new StallWatch(_time, _loggers.CreateLogger<StallWatch>());
        _ = _watch.StartingAsync(CancellationToken.None);
    }

    public void Dispose()
    {
        _watch.Dispose();
        _loggers.Dispose();
    }

    [Fact]
    public void BeatsOnTimeAreNoStall()
    {
        _time.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(0, _watch.Stalls);
        Assert.Empty(_log.Messages);
    }

    [Fact]
    public void AGapOverTheThresholdIsOneStall_LoggedAtTheNextBeat()
    {
        _time.Jump(StallWatch.Threshold + TimeSpan.FromMilliseconds(1));
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(1, _watch.Stalls);
        Assert.Contains(_log.Messages, message => message.Contains("held up", StringComparison.Ordinal));
    }

    [Fact]
    public void AGapAtTheThresholdIsNoStall()
    {
        _time.Jump(StallWatch.Threshold);

        Assert.Equal(0, _watch.Stalls);
    }

    [Fact]
    public void AStallInProgressCountsWhenRead_AndOnlyOnce()
    {
        // As a status answered the moment the process goes on, before the timer beats.
        _time.Advance(StallWatch.Period);
        _time.Skip(StallWatch.Threshold + TimeSpan.FromMilliseconds(50));

        Assert.Equal(1, _watch.Stalls);
        Assert.Equal(1, _watch.Stalls);
        _time.Advance(StallWatch.Period);
        Assert.Equal(1, _watch.Stalls);
        Assert.Single(_log.Messages);
    }

    [Fact]
    public void EachStallCounts()
    {
        for (var i = 0; i < 3; i++)
        {
            _time.Jump(TimeSpan.FromSeconds(2));
            _time.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.Equal(3, _watch.Stalls);
    }

    [Fact]
    public async Task OnceTheHostIsStoppingNothingCounts()
    {
        await _watch.StoppingAsync(CancellationToken.None);

        _time.Skip(TimeSpan.FromSeconds(5));

        Assert.Equal(0, _watch.Stalls);
    }
}
