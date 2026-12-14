using System.Net;
using System.Net.Sockets;

namespace Pen.Proxy.Egress;

/// <summary>Resolves the hosts the egress proxy connects to: DNS, or a script in tests.</summary>
internal interface IHostResolver
{
    /// <summary>Looks up <paramref name="name"/>'s addresses.</summary>
    /// <param name="name">A normalized host name: lowercase, without a trailing dot.</param>
    /// <param name="cancellationToken">Cancelled at the connect timeout or when the server stops.</param>
    /// <returns>The addresses, possibly none.</returns>
    /// <exception cref="SocketException">The name doesn't resolve.</exception>
    public ValueTask<IPAddress[]> ResolveAsync(string name, CancellationToken cancellationToken);
}
