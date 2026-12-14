using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Pen.Shared.Control;

namespace Pen.Proxy.Tests;

/// <summary>A raw client of the control socket, for service tests: lines in, lines out, each read bounded.</summary>
internal sealed class TestControlClient : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly PipeReader _reader;

    private TestControlClient(Socket socket)
    {
        _socket = socket;
        _stream = new NetworkStream(socket, ownsSocket: true);
        _reader = PipeReader.Create(_stream, new StreamPipeReaderOptions(leaveOpen: true));
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    /// <summary>Connects to the socket at <paramref name="path"/>.</summary>
    public static async Task<TestControlClient> ConnectAsync(string path)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), Cancellation);
            return new TestControlClient(socket);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Connects and says hello, checking the server's.</summary>
    public static async Task<TestControlClient> GreetAsync(string path)
    {
        var client = await ConnectAsync(path);
        var hello = await client.AskAsync(new ControlRequest.Hello(ControlProtocol.Version));
        Assert.Equal(new ControlReply.Hello(ControlProtocol.Version), hello);
        return client;
    }

    public async Task SendAsync(string line) => await SendBytesAsync(Encoding.UTF8.GetBytes(line + "\n"));

    public async Task SendBytesAsync(byte[] bytes) => await _stream.WriteAsync(bytes, Cancellation);

    public async Task SendAsync(ControlRequest request) =>
        await SendAsync(JsonSerializer.Serialize(request, ControlJson.Default.ControlRequest));

    public async Task<ControlReply> AskAsync(ControlRequest request)
    {
        await SendAsync(request);
        return await ReadReplyAsync();
    }

    /// <summary>Stops sending, as the bridge does when its stdin closes.</summary>
    public void HalfClose() => _socket.Shutdown(SocketShutdown.Send);

    /// <summary>Reads the next line, without its newline.</summary>
    /// <returns>The line, or null once the server has closed the connection.</returns>
    public async Task<string?> ReadLineAsync()
    {
        while (true)
        {
            var result = await _reader.ReadAsync(Cancellation).AsTask().WaitAsync(Patience, Cancellation);
            var buffer = result.Buffer;
            var newline = buffer.PositionOf((byte)'\n');
            if (newline is { } at)
            {
                var line = Encoding.UTF8.GetString(buffer.Slice(0, at));
                _reader.AdvanceTo(buffer.GetPosition(1, at));
                return line;
            }
            _reader.AdvanceTo(buffer.Start, buffer.End);
            if (result.IsCompleted)
                return null;
        }
    }

    public async Task<ControlReply> ReadReplyAsync()
    {
        var line = await ReadLineAsync();
        Assert.NotNull(line);
        var reply = JsonSerializer.Deserialize(line, ControlJson.Default.ControlReply);
        Assert.NotNull(reply);
        return reply;
    }

    /// <summary>Reads until the server closes the connection.</summary>
    /// <returns>The lines read before it closed.</returns>
    public async Task<List<string>> ReadToEndAsync()
    {
        var lines = new List<string>();
        while (await ReadLineAsync() is { } line)
            lines.Add(line);
        return lines;
    }

    public async ValueTask DisposeAsync()
    {
        await _reader.CompleteAsync();
        await _stream.DisposeAsync();
    }
}
