using Pen.Platform;
using Pen.Shared.Control;

namespace Pen.Sessions;

/// <summary>A session's pen-proxy events, on a connection of their own, read with a deadline each.</summary>
/// <remarks>
/// Requests sent on the subscribed connection (<see cref="Send"/>) are answered in order, their replies coming among
/// the events; each reply has <paramref name="exchange"/> from its request, past which, once the bridge has nothing
/// more to read, the bridge is killed and the stream ends, as <see cref="ProxyControl"/>'s exchanges do. Everything
/// in an event or a reply is the proxy's: the caller escapes it when printing.
/// </remarks>
/// <param name="bridge">The subscribed bridge, which this owns.</param>
/// <param name="exchange">How long each request's reply may take.</param>
/// <param name="grace">How long the bridge has to exit once the stream is closed, before it's killed.</param>
/// <param name="clock">The clock the replies' deadlines run on.</param>
internal sealed class ProxyEventStream(ProcLink bridge, TimeSpan exchange, TimeSpan grace, TimeProvider clock)
    : IDisposable
{
    /// <summary>The requests sent and not yet answered, oldest first, each with when it was sent.</summary>
    private readonly Queue<(ControlRequest Request, long Sent)> _pending = new();

    /// <summary>Gets whether the stream has ended: nothing sent on it reaches the proxy any more.</summary>
    public bool HasEnded { get; private set; }

    /// <summary>Sends <paramref name="request"/> on the subscribed connection; its reply comes from
    /// <see cref="Read"/>, in the order sent.</summary>
    /// <remarks>Never blocks. Sent after the stream has ended, it's dropped: every read says the stream has ended.
    /// </remarks>
    public void Send(ControlRequest request)
    {
        if (HasEnded)
            return;
        ProxyControl.Send(bridge, request);
        _pending.Enqueue((request, clock.GetTimestamp()));
    }

    /// <summary>Waits up to <paramref name="timeout"/> for the next event or reply.</summary>
    /// <returns>An event, a count of events lost before the next one, a reply with the request it answers, nothing
    /// in time, or the end of the stream, after which every read ends.</returns>
    public ProxyStreamRead Read(TimeSpan timeout)
    {
        if (HasEnded)
            return new ProxyStreamRead.Ended("the stream has ended");
        var wait = timeout;
        var overdue = false;
        if (_pending.TryPeek(out var oldest))
        {
            var left = exchange - clock.GetElapsedTime(oldest.Sent);
            // Past the deadline, what the bridge already has still counts as in time: it may have come while the
            // caller was busy. Only nothing at all ends the stream.
            overdue = left <= TimeSpan.Zero;
            if (overdue)
                wait = TimeSpan.Zero;
            else if (left < wait)
                wait = left;
        }
        var read = bridge.Read(wait);
        if (read is LinkRead.TimedOut)
        {
            return overdue
                ? End($"pen-proxy didn't answer within {exchange.TotalSeconds:0.##} s")
                : new ProxyStreamRead.Idle();
        }
        if (read is LinkRead.Line line)
        {
            switch (ProxyControl.ParseReply(line.Bytes))
            {
                case ControlReply.Event domainEvent:
                    return new ProxyStreamRead.Event(domainEvent.Body);
                case ControlReply.Dropped dropped:
                    return new ProxyStreamRead.Dropped(dropped.Count);
                case (ControlReply.Asking or ControlReply.Answered or ControlReply.Error) and var reply
                    when _pending.TryDequeue(out var answered):
                    return new ProxyStreamRead.Reply(answered.Request, reply);
            }
        }
        return End(read switch
        {
            LinkRead.Line => "pen-proxy sent something that isn't an event or a reply to a request",
            LinkRead.OverLimit => $"pen-proxy sent a line over {ControlProtocol.MaxLineBytes} bytes",
            _ => "pen-proxy closed the stream",
        });
    }

    /// <summary>Unsubscribes, letting the bridge finish first.</summary>
    public void Dispose()
    {
        bridge.Close(grace);
        bridge.Dispose();
    }

    /// <summary>Ends the stream, killing the bridge.</summary>
    private ProxyStreamRead.Ended End(string reason)
    {
        HasEnded = true;
        _pending.Clear();
        bridge.Kill();
        return new ProxyStreamRead.Ended(reason);
    }
}

/// <summary>What <see cref="ProxyEventStream.Read"/> got.</summary>
internal abstract record ProxyStreamRead
{
    private ProxyStreamRead()
    {
    }

    /// <summary>An event. Hostnames and paths in it are the agent's: escape them with <c>Out.Field</c>.</summary>
    /// <param name="Body">The event.</param>
    public sealed record Event(ProxyEvent Body) : ProxyStreamRead;

    /// <summary>The proxy lost events here because Pen read too slowly.</summary>
    /// <param name="Count">How many.</param>
    public sealed record Dropped(long Count) : ProxyStreamRead;

    /// <summary>The reply to a request sent on the stream (<see cref="ProxyEventStream.Send"/>).</summary>
    /// <param name="Request">The request it answers: the oldest one not answered yet.</param>
    /// <param name="Body">The reply: <see cref="ControlReply.Asking"/>, <see cref="ControlReply.Answered"/> or
    /// <see cref="ControlReply.Error"/>, whose message is the proxy's.</param>
    public sealed record Reply(ControlRequest Request, ControlReply Body) : ProxyStreamRead;

    /// <summary>Nothing came in time; the stream goes on.</summary>
    public sealed record Idle : ProxyStreamRead;

    /// <summary>The stream has ended; subscribe again for more.</summary>
    /// <param name="Reason">Why.</param>
    public sealed record Ended(string Reason) : ProxyStreamRead;
}
