using Pen.Platform;
using Pen.Shared.Control;

namespace Pen.Sessions;

/// <summary>A session's pen-proxy events, on a connection of their own, read with a deadline each.</summary>
/// <param name="bridge">The subscribed bridge, which this owns.</param>
/// <param name="grace">How long the bridge has to exit once the stream is closed, before it's killed.</param>
internal sealed class ProxyEventStream(ProcLink bridge, TimeSpan grace) : IDisposable
{
    private bool _ended;

    /// <summary>Waits up to <paramref name="timeout"/> for the next event.</summary>
    /// <returns>An event, a count of events lost before the next one, nothing in time, or the end of the stream,
    /// after which every read ends.</returns>
    public ProxyStreamRead Read(TimeSpan timeout)
    {
        if (_ended)
            return new ProxyStreamRead.Ended("the stream has ended");
        var read = bridge.Read(timeout);
        if (read is LinkRead.TimedOut)
            return new ProxyStreamRead.Idle();
        if (read is LinkRead.Line line)
        {
            switch (ProxyControl.ParseReply(line.Bytes))
            {
                case ControlReply.Event domainEvent:
                    return new ProxyStreamRead.Event(domainEvent.Body);
                case ControlReply.Dropped dropped:
                    return new ProxyStreamRead.Dropped(dropped.Count);
            }
        }
        _ended = true;
        bridge.Kill();
        return new ProxyStreamRead.Ended(read switch
        {
            LinkRead.Line => "pen-proxy sent something that isn't an event",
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

    /// <summary>Nothing came in time; the stream goes on.</summary>
    public sealed record Idle : ProxyStreamRead;

    /// <summary>The stream has ended; subscribe again for more.</summary>
    /// <param name="Reason">Why.</param>
    public sealed record Ended(string Reason) : ProxyStreamRead;
}
