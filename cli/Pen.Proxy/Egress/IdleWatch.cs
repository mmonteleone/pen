namespace Pen.Proxy.Egress;

/// <summary>Cancels a tunnel or a forwarded request once it has carried nothing for its idle timeout, when it's
/// aborted, or when the server stops.</summary>
/// <remarks>
/// Marking activity is one timestamp write, so the relay can do it for every read and write. One timer, rearmed only
/// when it fires early, checks how long it's been.
/// </remarks>
internal sealed class IdleWatch : IDisposable
{
    private readonly TimeProvider _time;
    private readonly TimeSpan _limit;
    private readonly CancellationTokenSource _cancel;
    private readonly ITimer _timer;
    private long _lastActivity;

    /// <summary>Starts watching, counting from now.</summary>
    /// <param name="limit">How long the tunnel may carry nothing.</param>
    /// <param name="time">The clock.</param>
    /// <param name="stoppingToken">Cancelled when the server stops.</param>
    public IdleWatch(TimeSpan limit, TimeProvider time, CancellationToken stoppingToken)
    {
        _time = time;
        _limit = limit;
        _lastActivity = time.GetTimestamp();
        _cancel = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _timer = time.CreateTimer(static state => ((IdleWatch)state!).Check(), this, limit, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Gets the token cancelled when the tunnel should close.</summary>
    public CancellationToken Token => _cancel.Token;

    /// <summary>Records that the tunnel carried something just now.</summary>
    public void Touch() => Volatile.Write(ref _lastActivity, _time.GetTimestamp());

    /// <summary>Closes the tunnel now: one direction failed.</summary>
    /// <remarks>Only the connection that owns this calls it, before it disposes this.</remarks>
    public void Abort() => _cancel.Cancel();

    public void Dispose()
    {
        _timer.Dispose();
        _cancel.Dispose();
    }

    private void Check()
    {
        var idle = _time.GetElapsedTime(Volatile.Read(ref _lastActivity));
        try
        {
            if (idle >= _limit)
                _cancel.Cancel();
            else
                _timer.Change(_limit - idle, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // The tunnel ended as the timer fired.
        }
    }
}
