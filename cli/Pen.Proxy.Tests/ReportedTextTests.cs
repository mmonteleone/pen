using System.Buffers;
using System.Text;
using Pen.Proxy.Egress;

namespace Pen.Proxy.Tests;

public class ReportedTextTests
{
    private static byte[] Bytes(string text) => Encoding.Latin1.GetBytes(text);

    [Fact]
    public void CapsAHostAt256Characters_AndShowsOnlyVisibleAscii()
    {
        Assert.Equal(new string('a', 256), ReportedText.Host(Bytes(new string('a', 300))));
        Assert.Equal("a?b?c?d", ReportedText.Host(Bytes("a béc\u0000d")));
        Assert.Equal("", ReportedText.Host([]));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("CONNECT")]
    [InlineData("OPTIONS")]
    public void UsesOneStringForEachCommonMethod(string method) =>
        Assert.Same(ReportedText.Method(Bytes(method)), ReportedText.Method(Bytes(method)));

    [Fact]
    public void CapsAMethodAt32Characters() =>
        Assert.Equal(new string('M', 32), ReportedText.Method(Bytes(new string('M', 100))));

    [Theory]
    [InlineData("GET http://x/ HTTP/1.1\r\n\r\n", "GET", "http://x/")]
    [InlineData("GET http://x/", "GET", "http://x/")]
    [InlineData("GET", "GET", "")]
    [InlineData("", "", "")]
    [InlineData("GET\r\nX: y z", "GET", "")]
    [InlineData(" x", "", "x")]
    public void ReadsTheMethodAndTargetOfAnyRequestStart(string start, string method, string target)
    {
        Assert.Equal((method, target), ReportedText.ReadRequestLine(Bytes(start)));
        Assert.Equal((method, target), ReportedText.ReadRequestLine(new ReadOnlySequence<byte>(Bytes(start))));
    }

    [Fact]
    public void ReadsOnlyTheStartOfALongRequest()
    {
        var (method, target) = ReportedText.ReadRequestLine(Bytes("GET http://" + new string('a', 100_000)));

        Assert.Equal(("GET", 256), (method, target.Length));
    }
}
