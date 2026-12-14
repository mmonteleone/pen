using System.Net;

namespace Pen.Proxy.Egress;

/// <summary>A network interface as <see cref="InternalAddress"/> sees it.</summary>
/// <param name="Name">Its name, for messages.</param>
/// <param name="IsLoopback">Whether it's the loopback interface.</param>
/// <param name="HasGateway">Whether any route goes through a gateway on it.</param>
/// <param name="Addresses">Its unicast addresses.</param>
internal sealed record NetworkInterfaceAddresses(
    string Name, bool IsLoopback, bool HasGateway, IReadOnlyList<IPAddress> Addresses);
