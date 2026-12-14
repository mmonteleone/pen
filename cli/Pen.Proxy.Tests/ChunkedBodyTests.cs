using System.Buffers;
using System.Text;
using Pen.Proxy.Egress;

namespace Pen.Proxy.Tests;

public class ChunkedBodyTests
{
    /// <summary>Reads <paramref name="text"/> through a chunked body in pieces of <paramref name="pieceSize"/>
    /// bytes, as a pipe would hand them over.</summary>
    /// <returns>The data, the last step, and how many bytes were read.</returns>
    private static (string Data, ChunkStep Step, long Consumed) Read(string text, int pieceSize = int.MaxValue)
    {
        var bytes = Encoding.Latin1.GetBytes(text);
        var body = new ChunkedBody(1024);
        var data = new StringBuilder();
        var start = 0;
        var available = Math.Min(pieceSize, bytes.Length);
        while (true)
        {
            var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(bytes, start, available - start));
            ChunkStep step;
            while ((step = body.Read(ref reader, 7, out var piece)) == ChunkStep.Data)
                data.Append(Encoding.Latin1.GetString(piece.ToArray()));
            start += (int)reader.Consumed;
            if (step != ChunkStep.NeedMore || available == bytes.Length)
                return (data.ToString(), step, start);
            available = Math.Min(available + pieceSize, bytes.Length);
        }
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    public void ReadsChunksInAnyPieces(int pieceSize)
    {
        const string body = "5\r\nhello\r\n1;a=b\r\n \r\nF \t;x\r\n0123456789abcde\r\n0\r\nX-T: 1\r\nY: 2\r\n\r\n";

        var (data, step, consumed) = Read(body + "NEXT", pieceSize);

        Assert.Equal(("hello 0123456789abcde", ChunkStep.End), (data, step));
        Assert.Equal(body.Length, consumed);
    }

    [Fact]
    public void WaitsForMore_UntilTheTrailersBlankLine()
    {
        Assert.Equal(ChunkStep.NeedMore, Read("0\r\n").Step);
        Assert.Equal(ChunkStep.NeedMore, Read("0\r\nX: 1\r\n").Step);
        Assert.Equal(ChunkStep.NeedMore, Read("3\r\nab").Step);
        Assert.Equal(ChunkStep.NeedMore, Read("3\r\nabc\r").Step);
        Assert.Equal(ChunkStep.End, Read("0\r\n\r\n").Step);
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("g\r\n")]
    [InlineData("-1\r\n")]
    [InlineData("+1\r\n")]
    [InlineData("0x1\r\n")]
    [InlineData(" 1\r\n")]
    [InlineData("1 \r\n")]
    [InlineData("1 x\r\n")]
    [InlineData("1\n")]
    [InlineData("1\r\r\n")]
    [InlineData("1;\u0000\r\n")]
    [InlineData("1\r\nab\r\n")]
    [InlineData("1\r\na\n")]
    [InlineData("1\r\naXY")]
    [InlineData("00000000000000001\r\n")]
    [InlineData("8000000000000000\r\n")]
    [InlineData("0\r\nX\r\n\r\n")]
    [InlineData("0\r\n folded\r\n\r\n")]
    [InlineData("0\r\nX: 1\n\r\n")]
    [InlineData("0\r\n\n")]
    public void RefusesMalformedChunks(string text) => Assert.Equal(ChunkStep.Malformed, Read(text).Step);

    [Fact]
    public void RefusesALineOverTheLimit_EvenBeforeItEnds()
    {
        var line = "1;" + new string('a', ChunkedBody.MaxLineLength);

        Assert.Equal(ChunkStep.Malformed, Read(line).Step);
        Assert.Equal(ChunkStep.Malformed, Read(line + "\r\n").Step);
        var (data, step, _) = Read("1;" + new string('a', ChunkedBody.MaxLineLength - 2) + "\r\nx");
        Assert.Equal(("x", ChunkStep.NeedMore), (data, step));
    }

    [Fact]
    public void RefusesATrailerOverItsLimit()
    {
        var field = "X: " + new string('a', 500) + "\r\n";

        Assert.Equal(ChunkStep.End, Read("0\r\n" + field + "\r\n").Step);
        Assert.Equal(ChunkStep.Malformed, Read("0\r\n" + field + field + field + "\r\n").Step);
    }

    [Fact]
    public void LeavesTheReaderAtTheStartOfWhatsMalformed()
    {
        var (data, step, consumed) = Read("3\r\nabc\r\nzz\r\n");

        Assert.Equal(("abc", ChunkStep.Malformed, 8), (data, step, consumed));
    }

    [Fact]
    public void ReadsTheLargestSize()
    {
        var bytes = Encoding.ASCII.GetBytes("7fffffffffffffff\r\nab");
        var body = new ChunkedBody(1024);
        var reader = new SequenceReader<byte>(new ReadOnlySequence<byte>(bytes));

        Assert.Equal(ChunkStep.Data, body.Read(ref reader, long.MaxValue, out var data));
        Assert.Equal(2, data.Length);
        Assert.False(body.IsDone);
    }
}
