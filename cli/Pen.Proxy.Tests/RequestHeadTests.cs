using System.Buffers;
using System.Text;
using Pen.Proxy.Egress;

namespace Pen.Proxy.Tests;

public class RequestHeadTests
{
    private static byte[] Bytes(string text) => Encoding.Latin1.GetBytes(text);

    [Fact]
    public void ParsesAConnect()
    {
        var head = Bytes("CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\nUser-Agent: x\r\n\r\n");

        Assert.True(RequestHead.TryParse(head, out var parsed));

        Assert.True(parsed.IsConnect(head));
        Assert.Equal("CONNECT", Encoding.ASCII.GetString(head.AsSpan()[parsed.Method]));
        Assert.Equal("example.com:443", Encoding.ASCII.GetString(head.AsSpan()[parsed.Target]));
        Assert.Equal(
            "Host: example.com:443\r\nUser-Agent: x\r\n", Encoding.ASCII.GetString(head.AsSpan()[parsed.Headers]));
    }

    [Theory]
    [InlineData("CONNECT example.com:443 HTTP/1.0\r\n\r\n")]
    [InlineData("GET http://example.com/ HTTP/1.1\r\nHost: example.com\r\n\r\n")]
    [InlineData("connect example.com:443 HTTP/1.1\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\nX-Empty:\r\nX-Spaces:   a b  \r\nX-Tab:\ta\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\nX-Obs-Text: café\r\n\r\n")]
    public void ParsesWellFormedHeads(string text) => Assert.True(RequestHead.TryParse(Bytes(text), out _));

    [Fact]
    public void TellsConnectOnlyByItsExactName()
    {
        var head = Bytes("connect example.com:443 HTTP/1.1\r\n\r\n");

        Assert.True(RequestHead.TryParse(head, out var parsed));

        Assert.False(parsed.IsConnect(head));
    }

    [Theory]
    [InlineData("\r\n\r\n")]
    [InlineData("\r\nCONNECT x:443 HTTP/1.1\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\nHost: x\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\nHost: x\rY: z\r\n\r\n")]
    [InlineData("CONNECT  x:443 HTTP/1.1\r\n\r\n")]
    [InlineData("CONNECT x:443  HTTP/1.1\r\n\r\n")]
    [InlineData(" CONNECT x:443 HTTP/1.1\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1 \r\n\r\n")]
    [InlineData("CONNECT x:443\r\n\r\n")]
    [InlineData("CONNECT\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/2.0\r\n\r\n")]
    [InlineData("CONNECT x:443 http/1.1\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1x\r\n\r\n")]
    [InlineData("CON(NECT x:443 HTTP/1.1\r\n\r\n")]
    [InlineData("CONNECT xé:443 HTTP/1.1\r\n\r\n")]
    [InlineData("CONNECT x\t:443 HTTP/1.1\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\nNo-Colon\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\n: no name\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\nHost : x\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\nHo st: x\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\nHost: x\r\n folded\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\nHost: x\r\n\tfolded\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\nHost: a\u0000b\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\nHost: a\u007fb\r\n\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\n\r\nextra")]
    [InlineData("CONNECT x:443 HTTP/1.1\r\nHost: x\r\n")]
    public void RefusesMalformedHeads(string text) => Assert.False(RequestHead.TryParse(Bytes(text), out _));

    [Fact]
    public void FindsTheEndOfAHeadAcrossSegments()
    {
        var head = Bytes("CONNECT x:443 HTTP/1.1\r\nHost: x\r\n\r\n");
        // Split inside the final CRLF CRLF, with the next request's bytes after it.
        var sequence = CreateSequence(head[..^3], [.. head[^3..], .. Bytes("tls")]);

        Assert.True(RequestHead.TryFindEnd(sequence, out var length));

        Assert.Equal(head.Length, length);
    }

    [Theory]
    [InlineData("CONNECT x:443 HTTP/1.1\r\nHost: x\r\n")]
    [InlineData("CONNECT x:443 HTTP/1.1\n\n")]
    [InlineData("")]
    public void FindsNoEndUntilTheBlankLine(string text)
    {
        Assert.False(RequestHead.TryFindEnd(new ReadOnlySequence<byte>(Bytes(text)), out var length));
        Assert.Equal(0, length);
    }

    [Fact]
    public void AllocatesNothing()
    {
        var head = Bytes("CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\nUser-Agent: curl\r\n\r\n");
        var sequence = new ReadOnlySequence<byte>(head);
        RequestHead.TryFindEnd(sequence, out _);
        RequestHead.TryParse(head, out _);

        var before = GC.GetAllocatedBytesForCurrentThread();
        RequestHead.TryFindEnd(sequence, out var length);
        RequestHead.TryParse(head.AsSpan(0, (int)length), out var parsed);
        ConnectAuthority.TryParse(head.AsSpan()[parsed.Target], out _, out _);

        Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread());
    }

    private static ReadOnlySequence<byte> CreateSequence(byte[] first, byte[] second)
    {
        var start = new Segment(first, 0);
        var end = start.Append(second);
        return new ReadOnlySequence<byte>(start, 0, end, second.Length);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(byte[] bytes, long runningIndex)
        {
            Memory = bytes;
            RunningIndex = runningIndex;
        }

        public Segment Append(byte[] bytes)
        {
            var next = new Segment(bytes, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }
}
