using System.Buffers;
using System.Net.Sockets;
using Microsoft.Win32.SafeHandles;

namespace Pen.Proxy.Control;

/// <summary>Joins a pair of streams (the console, for <c>pen-proxy control</c>) to the control socket.</summary>
/// <remarks>
/// Bytes flow both ways at once and are flushed as they arrive. When the input closes, the bridge half-closes the
/// socket and keeps relaying replies until the socket closes: the server must close a connection once it has
/// answered a client that half-closed it. The bridge also ends when the socket closes first, or when the output's
/// reader goes away (exit 0), and fails when the connection does (exit 3). It never times out on its own; whoever
/// runs it bounds each exchange.
/// </remarks>
internal sealed class ControlBridge(string socketPath)
{
    private const int BufferSize = 16 * 1024;

    /// <summary>Opens a raw, unbuffered stream that writes to <paramref name="handle"/>.</summary>
    /// <remarks>Unlike the console's stream, a write to a pipe whose reader has gone fails (EPIPE), which ends
    /// the bridge.</remarks>
    /// <param name="handle">The descriptor to write to, such as stdout's.</param>
    /// <returns>The stream; the caller disposes it.</returns>
    public static Stream OpenOutput(SafeFileHandle handle) => new FileStream(handle, FileAccess.Write, bufferSize: 0);

    /// <summary>Exits after the socket closed, or after the output's reader went away.</summary>
    public const int ClosedExitCode = 0;

    /// <summary>Exits when the control socket couldn't be reached.</summary>
    public const int ConnectFailedExitCode = 1;

    /// <summary>Exits when the connection failed (reset, for example) after it was made.</summary>
    /// <remarks>Distinct from <see cref="ConnectFailedExitCode"/> because the server may have acted on part of
    /// the request, and from the usage error's 2.</remarks>
    public const int ConnectionFailedExitCode = 3;

    /// <summary>Connects to the control socket and relays both ways until the socket closes.</summary>
    /// <param name="input">What to send to the socket (stdin).</param>
    /// <param name="output">Where the socket's bytes go (stdout).</param>
    /// <param name="error">Where a failure is described (stderr).</param>
    /// <param name="cancellationToken">Ends the bridge early.</param>
    /// <returns><see cref="ClosedExitCode"/>, <see cref="ConnectFailedExitCode"/> or
    /// <see cref="ConnectionFailedExitCode"/>.</returns>
    public async Task<int> RunAsync(Stream input, Stream output, TextWriter error, CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
        }
        catch (SocketException ex)
        {
            await error.WriteLineAsync($"pen-proxy: {DescribeConnectFailure(ex.SocketErrorCode)}");
            return ConnectFailedExitCode;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var connection = new NetworkStream(socket, ownsSocket: false);
        var sending = SendInputAsync(input, connection, socket, stop.Token);
        var received = await RelayAsync(connection, output, stop.Token);
        // A pending console read may ignore cancellation; it ends with the process.
        await stop.CancelAsync();
        // Only a send that has already finished is consulted: waiting for it could wait on the console.
        var sendFailed = sending.IsCompletedSuccessfully && await sending is RelayEnd.WriteFailed;
        if (received is not RelayEnd.ReadFailed && !sendFailed)
            return ClosedExitCode;
        await error.WriteLineAsync($"pen-proxy: the connection to the control socket {socketPath} failed");
        return ConnectionFailedExitCode;
    }

    /// <summary>Words a failure to connect; exception messages are resource keys in the published build.</summary>
    private string DescribeConnectFailure(SocketError error) => error switch
    {
        // No socket file (AddressNotAvailable, from ENOENT), or a file nothing listens on.
        SocketError.AddressNotAvailable or SocketError.ConnectionRefused =>
            $"pen-proxy isn't listening on {socketPath}",
        SocketError.AccessDenied => $"can't connect to the control socket {socketPath}: permission denied",
        _ => $"can't connect to the control socket {socketPath}: {error}",
    };

    /// <summary>Copies <paramref name="input"/> to the socket, then half-closes the socket's sending side.</summary>
    /// <remarks>Never fails: the bridge doesn't wait for it. Its end only tells the server no more is coming.
    /// </remarks>
    /// <returns>How the copy ended; <see cref="RelayEnd.WriteFailed"/> means the socket failed.</returns>
    private static async Task<RelayEnd> SendInputAsync(
        Stream input, NetworkStream connection, Socket socket, CancellationToken cancellationToken)
    {
        var end = await RelayAsync(input, connection, cancellationToken);
        try
        {
            socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // The socket closed first; that already ended the bridge.
        }
        return end;
    }

    /// <summary>Copies <paramref name="from"/> to <paramref name="to"/>, flushing each read.</summary>
    /// <returns>How the copy ended, which never throws.</returns>
    private static async Task<RelayEnd> RelayAsync(Stream from, Stream to, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (true)
            {
                int read;
                try
                {
                    read = await from.ReadAsync(buffer.AsMemory(), cancellationToken);
                }
                catch (Exception ex) when (IsRelayFailure(ex))
                {
                    return ex is OperationCanceledException ? RelayEnd.Closed : RelayEnd.ReadFailed;
                }
                if (read == 0)
                    return RelayEnd.Closed;
                try
                {
                    await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    await to.FlushAsync(cancellationToken);
                }
                catch (Exception ex) when (IsRelayFailure(ex))
                {
                    return ex is OperationCanceledException ? RelayEnd.Closed : RelayEnd.WriteFailed;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool IsRelayFailure(Exception ex) =>
        ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException;

    /// <summary>How a copy ended.</summary>
    private enum RelayEnd
    {
        /// <summary>The source reached its end, or the bridge stopped the copy.</summary>
        Closed,

        /// <summary>Reading the source failed.</summary>
        ReadFailed,

        /// <summary>Writing the destination failed.</summary>
        WriteFailed,
    }
}
