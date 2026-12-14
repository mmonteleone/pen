using System.Net;

namespace Pen.Proxy.Egress;

/// <summary>Resolves hosts through the container's resolver.</summary>
/// <remarks>Each name is looked up as an absolute name, so the resolver's search domains never turn it into another:
/// the name the policy decided on is the name looked up. Where the lookup itself can't be cancelled (that needs a libc
/// with getaddrinfo_a), the wait for it still ends with the token.</remarks>
internal sealed class DnsHostResolver : IHostResolver
{
    public async ValueTask<IPAddress[]> ResolveAsync(string name, CancellationToken cancellationToken) =>
        await Dns.GetHostAddressesAsync(name + ".", cancellationToken).WaitAsync(cancellationToken);
}
