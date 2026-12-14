using System.Net;
using Pen.Proxy.Egress;

namespace Pen.Proxy.Tests;

public class InternalAddressTests
{
    private static NetworkInterfaceAddresses Interface(
        string name, bool gateway, params string[] addresses) =>
        new(name, IsLoopback: name == "lo", gateway, [.. addresses.Select(IPAddress.Parse)]);

    [Fact]
    public void PicksTheInterfaceWithoutAGateway()
    {
        var address = InternalAddress.Select(
        [
            Interface("lo", gateway: false, "127.0.0.1", "::1"),
            Interface("eth0", gateway: true, "192.168.97.2"),
            Interface("eth1", gateway: false, "192.168.107.2", "fe80::1"),
        ]);

        Assert.Equal(IPAddress.Parse("192.168.107.2"), address);
    }

    [Fact]
    public void IgnoresInterfacesWithoutAnIPv4Address()
    {
        var address = InternalAddress.Select(
        [
            Interface("tunl0", gateway: false),
            Interface("sit0", gateway: false, "::1:2"),
            Interface("eth0", gateway: false, "10.0.3.4"),
            Interface("eth1", gateway: true, "10.0.4.4"),
        ]);

        Assert.Equal(IPAddress.Parse("10.0.3.4"), address);
    }

    [Fact]
    public void RefusesWhenEveryInterfaceHasAGateway() =>
        Assert.Throws<InvalidOperationException>(() => InternalAddress.Select(
        [
            Interface("lo", gateway: false, "127.0.0.1"),
            Interface("eth0", gateway: true, "192.168.97.2"),
        ]));

    [Fact]
    public void RefusesTwoInterfacesWithoutAGateway() =>
        Assert.Throws<InvalidOperationException>(() => InternalAddress.Select(
        [
            Interface("eth0", gateway: false, "192.168.97.2"),
            Interface("eth1", gateway: false, "192.168.107.2"),
        ]));

    [Fact]
    public void RefusesAnInterfaceWithTwoIPv4Addresses() =>
        Assert.Throws<InvalidOperationException>(() => InternalAddress.Select(
        [
            Interface("eth0", gateway: false, "192.168.97.2", "192.168.97.3"),
            Interface("eth1", gateway: true, "192.168.107.2"),
        ]));
}
