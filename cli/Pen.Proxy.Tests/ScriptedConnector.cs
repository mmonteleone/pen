using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Pen.Proxy.Egress;

namespace Pen.Proxy.Tests;

/// <summary>A connector that never leaves the machine: a connection to an address it's told to reach goes to a
/// loopback upstream; to any other address it's refused, or never completes.</summary>
internal sealed class ScriptedConnector : IUpstreamConnector
{
    private readonly ConcurrentDictionary<IPAddress, IPEndPoint> _reachable = new();
    private readonly ConcurrentDictionary<IPAddress, bool> _hanging = new();

    /// <summary>Gets or sets whether it fills each socket's send buffer before handing it over, so nothing more can be
    /// sent while its peer reads nothing.</summary>
    public bool FillSendBuffer { get; set; }

    /// <summary>Gets each endpoint asked for, in order.</summary>
    public ConcurrentQueue<IPEndPoint> Attempts { get; } = new();

    /// <summary>Sends connections to <paramref name="address"/> to <paramref name="upstream"/>.</summary>
    public void Reach(string address, IPEndPoint upstream) => _reachable[IPAddress.Parse(address)] = upstream;

    /// <summary>Makes connections to <paramref name="address"/> never complete, until cancelled.</summary>
    public void Hang(string address) => _hanging[IPAddress.Parse(address)] = true;

    public async ValueTask<Socket> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        Attempts.Enqueue(endpoint);
        if (_hanging.ContainsKey(endpoint.Address))
            await Task.Delay(Timeout.Infinite, cancellationToken);
        if (!_reachable.TryGetValue(endpoint.Address, out var upstream))
            throw new SocketException((int)SocketError.ConnectionRefused);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(upstream, cancellationToken);
            if (FillSendBuffer)
                Fill(socket);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Sends until the socket stays unwritable for a moment: its buffer and its peer's are full.</summary>
    private static void Fill(Socket socket)
    {
        var chunk = new byte[8192];
        socket.Blocking = false;
        try
        {
            while (socket.Poll(TimeSpan.FromMilliseconds(100), SelectMode.SelectWrite))
                socket.Send(chunk);
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock)
        {
            // Full, a moment ago.
        }
        finally
        {
            socket.Blocking = true;
        }
    }
}
