using System.Net;
using System.Net.Sockets;

namespace Pen.Proxy.Egress;

/// <summary>Connects to destinations over TCP.</summary>
internal sealed class SocketUpstreamConnector : IUpstreamConnector
{
    public async ValueTask<Socket> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
