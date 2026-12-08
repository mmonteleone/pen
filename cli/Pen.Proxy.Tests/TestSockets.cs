using System.Net.Sockets;
using System.Text;

namespace Pen.Proxy.Tests;

/// <summary>Reads and writes for loopback socket tests, each read bounded by the test's patience.</summary>
internal static class TestSockets
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public static async Task SendAllAsync(this Socket socket, string text) =>
        await socket.SendAllAsync(Encoding.Latin1.GetBytes(text));

    public static async Task SendAllAsync(this Socket socket, byte[] bytes)
    {
        var sent = 0;
        while (sent < bytes.Length)
            sent += await socket.SendAsync(bytes.AsMemory(sent), SocketFlags.None, Cancellation);
    }

    /// <summary>Receives exactly <paramref name="count"/> bytes.</summary>
    public static async Task<byte[]> ReceiveExactlyAsync(this Socket socket, int count)
    {
        var bytes = new byte[count];
        var received = 0;
        while (received < count)
        {
            var read = await ReceiveAsync(socket, bytes.AsMemory(received));
            Assert.True(read > 0, $"the peer closed after {received} of {count} bytes");
            received += read;
        }
        return bytes;
    }

    public static async Task<string> ReceiveTextAsync(this Socket socket, int length) =>
        Encoding.Latin1.GetString(await socket.ReceiveExactlyAsync(length));

    /// <summary>Receives until the peer stops sending.</summary>
    /// <returns>What it sent, or null when the connection was reset instead.</returns>
    public static async Task<byte[]?> ReceiveToEndAsync(this Socket socket)
    {
        var all = new MemoryStream();
        var buffer = new byte[16 * 1024];
        try
        {
            while (true)
            {
                var read = await ReceiveAsync(socket, buffer);
                if (read == 0)
                    return all.ToArray();
                all.Write(buffer, 0, read);
            }
        }
        catch (SocketException)
        {
            return null;
        }
    }

    /// <summary>Waits until the peer stops sending, having sent nothing more, and checks it didn't reset.</summary>
    public static async Task AssertEndedAsync(this Socket socket)
    {
        var rest = await socket.ReceiveToEndAsync();
        Assert.NotNull(rest);
        Assert.Empty(rest);
    }

    /// <summary>Waits until the peer has closed the connection, gracefully or not.</summary>
    public static async Task AssertClosedAsync(this Socket socket) =>
        Assert.True(await socket.ReceiveToEndAsync() is null or [], "the peer sent more before closing");

    /// <summary>Reads an HTTP head byte by byte, so nothing after it is consumed.</summary>
    /// <returns>The head, through its blank line.</returns>
    public static async Task<string> ReadHeadAsync(this Socket socket)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await ReceiveAsync(socket, one);
            Assert.True(read > 0, $"the peer closed after: {head}");
            head.Append((char)one[0]);
        }
        return head.ToString();
    }

    /// <summary>Receives until the peer stops sending, as text.</summary>
    /// <returns>What it sent, or null when the connection was reset instead.</returns>
    public static async Task<string?> ReceiveTextToEndAsync(this Socket socket) =>
        await socket.ReceiveToEndAsync() is { } bytes ? Encoding.Latin1.GetString(bytes) : null;

    /// <summary>Reads an HTTP response head byte by byte, so nothing after it is consumed, then its body by
    /// Content-Length.</summary>
    public static async Task<TestResponse> ReadResponseAsync(this Socket socket)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await ReceiveAsync(socket, one);
            Assert.True(read > 0, $"the proxy closed after: {head}");
            head.Append((char)one[0]);
        }
        var text = head.ToString();
        var status = int.Parse(text.AsSpan(9, 3), provider: null);
        var lengthLine = text.Split("\r\n").FirstOrDefault(
            line => line.StartsWith("Content-Length: ", StringComparison.Ordinal));
        var body = lengthLine is null ? "" : await socket.ReceiveTextAsync(int.Parse(lengthLine[16..], provider: null));
        return new TestResponse(status, text, body);
    }

    private static async Task<int> ReceiveAsync(Socket socket, Memory<byte> buffer) =>
        await socket.ReceiveAsync(buffer, SocketFlags.None, Cancellation).AsTask().WaitAsync(Patience, Cancellation);
}

/// <summary>An HTTP response the proxy sent.</summary>
/// <param name="Status">Its status code.</param>
/// <param name="Head">Its status line and headers.</param>
/// <param name="Body">Its body.</param>
internal sealed record TestResponse(int Status, string Head, string Body);
