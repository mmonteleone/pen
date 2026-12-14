using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Pen.Proxy.Health;

/// <summary>Counts the times pen-proxy was held up: a timer of its own that beats every <see cref="Period"/>, and a
/// gap between beats over <see cref="Threshold"/> is a stall, which <c>status</c> reports.</summary>
/// <remarks>
/// <para>The agent shares the proxy's PID namespace, and maybe its user, so it can stop pen-proxy with SIGSTOP and
/// let it go on again before a status goes unanswered; meanwhile nothing moves aside a repo it plants. A stop signal
/// stops every thread of the process, wherever it's sent, so the timer stops with the watcher and the gap shows once
/// the process runs again. The monotonic clock goes on while a process is stopped.</para>
/// <para>A stall in progress counts as soon as it's over the threshold, when it's read, so a status answered the
/// moment the process goes on again already counts it.</para>
/// <para>The threshold is five beats: well past a garbage collection, the thread pool's delays and the scheduler's,
/// as Docker gives each container a cgroup of its own and the kernel shares the CPU between them, so the agent's
/// load doesn't hold up the proxy's threads that long. And it's half the second the session's pen takes between
/// looks, so a stop the agent keeps under it holds the watcher up no longer than a look does.</para>
/// <para>Counting stops once the host is stopping, as draining is no stall.</para>
/// </remarks>
/// <param name="time">The clock, and the timer's.</param>
/// <param name="logger">Where each stall is logged.</param>
internal sealed partial class StallWatch(TimeProvider time, ILogger<StallWatch> logger)
    : IHostedLifecycleService, IDisposable
{
    /// <summary>How often the timer beats.</summary>
    public static readonly TimeSpan Period = TimeSpan.FromMilliseconds(100);

    /// <summary>How long a gap between beats is a stall.</summary>
    public static readonly TimeSpan Threshold = TimeSpan.FromMilliseconds(500);

    private readonly Lock _gate = new();
    private ITimer? _timer;
    private bool _stopping;

    // When the timer last beat, and whether the gap since has counted already.
    private long _beatAt;
    private bool _gapCounted;
    private long _stalls;

    /// <summary>Gets how many times the process was held up since it started, a stall in progress included.</summary>
    public long Stalls
    {
        get
        {
            lock (_gate)
            {
                Observe();
                return _stalls;
            }
        }
    }

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
            _beatAt = time.GetTimestamp();
        _timer = time.CreateTimer(static state => ((StallWatch)state!).Beat(), this, Period, Period);
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        Stop();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => Stop();

    private void Stop()
    {
        lock (_gate)
            _stopping = true;
        _timer?.Dispose();
    }

    /// <summary>The timer: counts the gap since the last beat if it's a stall, and starts the next.</summary>
    private void Beat()
    {
        TimeSpan gap;
        bool stalled;
        lock (_gate)
        {
            if (_stopping)
                return;
            gap = time.GetElapsedTime(_beatAt);
            stalled = Observe() || _gapCounted;
            _beatAt = time.GetTimestamp();
            _gapCounted = false;
        }
        if (stalled)
            LogStalled(logger, gap);
    }

    /// <summary>Counts the gap since the last beat once it's over the threshold.</summary>
    /// <returns>Whether this counted it.</returns>
    private bool Observe()
    {
        if (_stopping || _gapCounted || time.GetElapsedTime(_beatAt) <= Threshold)
            return false;
        _gapCounted = true;
        _stalls++;
        return true;
    }

    [LoggerMessage(EventId = 22, Level = LogLevel.Warning,
        Message = "pen-proxy was held up for {Gap} (stopped, or starved of CPU)")]
    private static partial void LogStalled(ILogger logger, TimeSpan gap);
}
