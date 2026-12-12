namespace Pen.Proxy.Tests;

/// <summary>A clock whose timestamps move on by a fixed step each time one is read, so work that reads it often takes
/// time by it however fast it runs, or, with no step, stand still until the test advances them. Its timers and wall
/// clock are the system's.</summary>
/// <param name="step">How far each read moves it.</param>
internal sealed class SteppingTimeProvider(TimeSpan step) : TimeProvider
{
    private long _ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Add(ref _ticks, step.Ticks);

    /// <summary>Moves its timestamps on by <paramref name="by"/>.</summary>
    public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
}
