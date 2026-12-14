using System.Net;
using System.Net.Sockets;
using Pen.Shared.Control;

namespace Pen.Proxy.Egress;

/// <summary>Picks the address <see cref="ProxyConfigFile.InternalNetwork"/> means: the IPv4 address of the
/// container's one network interface without a gateway.</summary>
/// <remarks>A session's proxy container is on the internal network it shares with the agent, which Docker gives no
/// gateway, and on the network it reaches the internet through, which has one and which the host can reach too.
/// Anything else (no such interface, two of them, or one with more than one IPv4 address) isn't a session's
/// container, so the proxy refuses to listen rather than guess.</remarks>
internal static class InternalAddress
{
    /// <summary>Picks the internal network's address from <paramref name="interfaces"/>.</summary>
    /// <exception cref="InvalidOperationException">There isn't exactly one interface without a gateway that has an
    /// IPv4 address, or it has more than one.</exception>
    public static IPAddress Select(IReadOnlyList<NetworkInterfaceAddresses> interfaces)
    {
        NetworkInterfaceAddresses? found = null;
        foreach (var candidate in interfaces)
        {
            if (candidate.IsLoopback || candidate.HasGateway || !candidate.Addresses.Any(IsIPv4))
                continue;
            if (found is not null)
            {
                throw new InvalidOperationException(
                    $"can't choose the internal network: {found.Name} and {candidate.Name} both have no gateway");
            }
            found = candidate;
        }
        if (found is null)
            throw new InvalidOperationException("can't find the internal network: every interface has a gateway");
        var addresses = found.Addresses.Where(IsIPv4).ToList();
        if (addresses.Count != 1)
        {
            throw new InvalidOperationException(
                $"can't choose the internal network's address: {found.Name} has {addresses.Count} IPv4 addresses");
        }
        return addresses[0];
    }

    private static bool IsIPv4(IPAddress address) => address.AddressFamily == AddressFamily.InterNetwork;
}
