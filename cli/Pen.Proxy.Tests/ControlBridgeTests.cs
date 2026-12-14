using System.IO.Pipelines;
using System.IO.Pipes;
using System.Net.Sockets;
using Microsoft.Win32.SafeHandles;
using System.Text;
using Pen.Proxy.Configuration;
using Pen.Proxy.Control;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public sealed class ControlBridgeTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly TempDir _dir = new("pen-proxy.");
    private readonly Pipe _input = new();
    private readonly Pipe _output = new();
    private readonly StringWriter _error = new();

    public void Dispose()
    {
        _error.Dispose();
        _dir.Dispose();
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private string SocketPath => Path.Combine(_dir.Path, "control.sock");

    private Socket Listen()
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
        listener.Listen(1);
        return listener;
    }

    private Task<int> StartBridge() => StartBridge(_output.Writer.AsStream());

    private Task<int> StartBridge(Stream output) =>
        new ControlBridge(SocketPath).RunAsync(_input.Reader.AsStream(), output, _error, Cancellation);

    private async Task WriteInputAsync(string text) =>
        await _input.Writer.WriteAsync(Encoding.UTF8.GetBytes(text), Cancellation);

    private async Task<string> ReadOutputAsync(int length)
    {
        var text = new StringBuilder();
        while (text.Length < length)
        {
            var result = await _output.Reader.ReadAsync(Cancellation).AsTask().WaitAsync(Patience, Cancellation);
            foreach (var segment in result.Buffer)
                text.Append(Encoding.UTF8.GetString(segment.Span));
            _output.Reader.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
                break;
        }
        return text.ToString();
    }

    private static async Task<string> ReceiveAsync(Socket socket, int length)
    {
        var buffer = new byte[length];
        var received = 0;
        while (received < length)
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(received), Cancellation)
                .AsTask().WaitAsync(Patience, Cancellation);
            if (read == 0)
                break;
            received += read;
        }
        return Encoding.UTF8.GetString(buffer, 0, received);
    }

    [Fact]
    public async Task RelaysBothWaysAtOnce_AndEndsWhenTheSocketCloses()
    {
        using var listener = Listen();
        var bridge = StartBridge();
        using var server = await listener.AcceptAsync(Cancellation).AsTask().WaitAsync(Patience, Cancellation);

        await server.SendAsync(Encoding.UTF8.GetBytes("hello\n"), Cancellation);
        Assert.Equal("hello\n", await ReadOutputAsync(6));
        await WriteInputAsync("ping\n");
        Assert.Equal("ping\n", await ReceiveAsync(server, 5));
        await server.SendAsync(Encoding.UTF8.GetBytes("pong\n"), Cancellation);
        Assert.Equal("pong\n", await ReadOutputAsync(5));

        server.Shutdown(SocketShutdown.Both);
        server.Close();

        Assert.Equal(0, await bridge.WaitAsync(Patience, Cancellation));
        Assert.Equal("", _error.ToString());
    }

    [Fact]
    public async Task ClosingTheInputHalfClosesTheSocket_AndRepliesStillArrive()
    {
        using var listener = Listen();
        var bridge = StartBridge();
        using var server = await listener.AcceptAsync(Cancellation).AsTask().WaitAsync(Patience, Cancellation);

        await WriteInputAsync("status\n");
        await _input.Writer.CompleteAsync();
        // Everything sent, then end of stream: the server reads 0 after the request.
        Assert.Equal("status\n", await ReceiveAsync(server, 64));
        await server.SendAsync(Encoding.UTF8.GetBytes("ok\n"), Cancellation);
        server.Close();

        Assert.Equal(0, await bridge.WaitAsync(Patience, Cancellation));
        Assert.Equal("ok\n", await ReadOutputAsync(3));
    }

    [Fact]
    public async Task AfterTheInputCloses_ASlowReplyStillArrives()
    {
        using var listener = Listen();
        var bridge = StartBridge();
        using var server = await listener.AcceptAsync(Cancellation).AsTask().WaitAsync(Patience, Cancellation);

        await WriteInputAsync("status\n");
        await _input.Writer.CompleteAsync();
        Assert.Equal("status\n", await ReceiveAsync(server, 64));
        await Task.Delay(TimeSpan.FromSeconds(1.5), Cancellation);
        Assert.False(bridge.IsCompleted);
        await server.SendAsync(Encoding.UTF8.GetBytes("ok\n"), Cancellation);
        server.Close();

        Assert.Equal(0, await bridge.WaitAsync(Patience, Cancellation));
        Assert.Equal("ok\n", await ReadOutputAsync(3));
    }

    [Fact]
    public async Task EndsWhenTheOutputsReaderGoesAway()
    {
        using var listener = Listen();
        // A pipe whose read end is closed: writing to it fails with EPIPE, as stdout does under `| head -n1`.
        var reader = new AnonymousPipeServerStream(PipeDirection.In);
        using var writeEnd = reader.ClientSafePipeHandle;
        await reader.DisposeAsync();
        Assert.False(writeEnd.IsClosed);
        using var handle = new SafeFileHandle(writeEnd.DangerousGetHandle(), ownsHandle: false);
        await using var output = ControlBridge.OpenOutput(handle);
        var bridge = StartBridge(output);
        using var server = await listener.AcceptAsync(Cancellation).AsTask().WaitAsync(Patience, Cancellation);

        // The server streams and never closes; only the failed write can end the bridge. The bridge closes its end
        // as it ends, which a send already past the loop's check meets as a broken pipe.
        var streaming = Task.Run(async () =>
        {
            while (!bridge.IsCompleted)
            {
                try
                {
                    await server.SendAsync(Encoding.UTF8.GetBytes("event\n"), Cancellation);
                }
                catch (SocketException)
                {
                    return;
                }
                await Task.Delay(10, Cancellation);
            }
        }, Cancellation);

        Assert.Equal(0, await bridge.WaitAsync(Patience, Cancellation));
        await streaming.WaitAsync(Patience, Cancellation);
    }

    [Fact]
    public async Task ExitsThreeAndSaysSoWhenTheConnectionIsReset()
    {
        // macOS ends the peer's stream normally instead; pen-proxy runs on Linux.
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux resets a Unix socket closed with unread data");
        using var listener = Listen();
        var bridge = StartBridge();
        using var server = await listener.AcceptAsync(Cancellation).AsTask().WaitAsync(Patience, Cancellation);

        // On Linux, closing a Unix socket with unread data resets the connection: the bridge's next read fails.
        await WriteInputAsync("request\n");
        await server.SendAsync(Encoding.UTF8.GetBytes("partial"), Cancellation);
        Assert.Equal("partial", await ReadOutputAsync(7));
        while (server.Available == 0)
            await Task.Delay(10, Cancellation);
        server.Close();

        Assert.Equal(ControlBridge.ConnectionFailedExitCode, await bridge.WaitAsync(Patience, Cancellation));
        Assert.Equal(
            $"pen-proxy: the connection to the control socket {SocketPath} failed{Environment.NewLine}",
            _error.ToString());
    }

    [Fact]
    public async Task ExitsOneAndSaysSoWhenNothingListens()
    {
        var exitCode = await StartBridge().WaitAsync(Patience, Cancellation);

        Assert.Equal(1, exitCode);
        Assert.Equal($"pen-proxy: pen-proxy isn't listening on {SocketPath}{Environment.NewLine}", _error.ToString());
    }

    [Fact]
    public async Task ExitsOneAndSaysSoWhenTheSocketIsStale()
    {
        // Bound but not listening: the socket file is there, but connecting is refused.
        using var bound = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        bound.Bind(new UnixDomainSocketEndPoint(SocketPath));

        var exitCode = await StartBridge().WaitAsync(Patience, Cancellation);

        Assert.Equal(1, exitCode);
        Assert.Equal($"pen-proxy: pen-proxy isn't listening on {SocketPath}{Environment.NewLine}", _error.ToString());
    }

    [Fact]
    public async Task PenProxyControlConnectsToTheDefaultSocketWithoutReadingProxyJson()
    {
        // Neither /etc/pen-proxy/proxy.json nor the default socket exists here: the bridge gets as far as connecting.
        Assert.SkipWhen(File.Exists(ControlOptions.DefaultSocketPath), "a control socket is listening on this host");

        var exitCode = await Program.BridgeAsync(_input.Reader.AsStream(), _output.Writer.AsStream(), _error,
            Cancellation).WaitAsync(Patience, Cancellation);

        Assert.Equal(ControlBridge.ConnectFailedExitCode, exitCode);
        Assert.Equal($"pen-proxy: pen-proxy isn't listening on {ControlOptions.DefaultSocketPath}{Environment.NewLine}",
            _error.ToString());
    }
}
