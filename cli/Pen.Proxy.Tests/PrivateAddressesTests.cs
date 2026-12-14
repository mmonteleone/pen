using System.Net;
using Pen.Proxy.Egress;

namespace Pen.Proxy.Tests;

public class PrivateAddressesTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.255.255.255")]
    [InlineData("10.0.0.1")]
    [InlineData("10.255.255.255")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.0.1")]
    [InlineData("192.168.255.255")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("100.127.255.255")]
    [InlineData("198.18.0.1")]
    [InlineData("198.19.255.255")]
    [InlineData("0.0.0.0")]
    [InlineData("0.1.2.3")]
    [InlineData("240.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("fc00::1")]
    [InlineData("fdff:ffff::1")]
    [InlineData("fe80::1")]
    [InlineData("febf::1")]
    [InlineData("fec0::1")]
    [InlineData("feff::1")]
    [InlineData("64:ff9b::1.2.3.4")]
    [InlineData("64:ff9b:1::1")]
    [InlineData("64:ff9b:1:ffff::1")]
    [InlineData("2002::1")]
    [InlineData("2002:ffff::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.1.2.3")]
    [InlineData("::ffff:169.254.169.254")]
    [InlineData("::2")]
    [InlineData("::10.1.2.3")]
    [InlineData("::127.0.0.1")]
    [InlineData("::169.254.169.254")]
    [InlineData("::192.168.0.1")]
    public void RefusesEveryPrivateRange(string address) =>
        Assert.True(PrivateAddresses.IsPrivate(IPAddress.Parse(address)));

    [Theory]
    [InlineData("1.1.1.1")]
    [InlineData("8.8.8.8")]
    [InlineData("9.255.255.255")]
    [InlineData("11.0.0.0")]
    [InlineData("126.255.255.255")]
    [InlineData("128.0.0.0")]
    [InlineData("172.15.255.255")]
    [InlineData("172.32.0.0")]
    [InlineData("192.167.255.255")]
    [InlineData("192.169.0.0")]
    [InlineData("169.253.255.255")]
    [InlineData("169.255.0.0")]
    [InlineData("100.63.255.255")]
    [InlineData("100.128.0.0")]
    [InlineData("198.17.255.255")]
    [InlineData("198.20.0.0")]
    [InlineData("1.0.0.0")]
    [InlineData("239.255.255.255")]
    [InlineData("2606:4700::1111")]
    [InlineData("2001:db8::1")]
    [InlineData("::1.1.1.1")]
    [InlineData("::8.8.8.8")]
    [InlineData("fb00::1")]
    [InlineData("fe7f::1")]
    [InlineData("64:ff9b:0:1::1")]
    [InlineData("64:ff9b:2::1")]
    [InlineData("64:ff9a::1")]
    [InlineData("2003::1")]
    [InlineData("::ffff:1.1.1.1")]
    public void AllowsPublicAddresses(string address) =>
        Assert.False(PrivateAddresses.IsPrivate(IPAddress.Parse(address)));

    [Fact]
    public void AllocatesNothing()
    {
        var address = IPAddress.Parse("2606:4700::1111");
        PrivateAddresses.IsPrivate(address);

        var before = GC.GetAllocatedBytesForCurrentThread();
        PrivateAddresses.IsPrivate(address);

        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }
}
