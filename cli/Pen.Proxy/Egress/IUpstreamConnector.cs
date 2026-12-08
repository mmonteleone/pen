using System.Net;
using System.Net.Sockets;

namespace Pen.Proxy.Egress;

/// <summary>Opens the egress proxy's connections to destinations: TCP, or a script in tests.</summary>
internal interface IUpstreamConnector
{
    /// <summary>Connects to <paramref name="endpoint"/>, an address the proxy vetted.</summary>
    /// <param name="endpoint">The address and port.</param>
    /// <param name="cancellationToken">Cancelled at the connect timeout or when the server stops.</param>
    /// <returns>The connected socket, which the caller disposes.</returns>
    /// <exception cref="SocketException">The connection failed.</exception>
    public ValueTask<Socket> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken);
}
