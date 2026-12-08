using System.Buffers;
using System.Net.Sockets;

namespace Pen.Proxy.Egress;

/// <summary>Relays bytes both ways between a client and its destination until both sides have finished.</summary>
/// <remarks>
/// Each direction ends on its own: when one side stops sending, the other side's sending half is shut down, and the
/// other direction carries on (half-close). The tunnel ends when both directions have ended, when either fails, when
/// it has been idle for the idle timeout, or when the server stops. Each direction has one pooled buffer, and
/// relaying allocates nothing per read or write.
/// </remarks>
internal static class Tunnel
{
    /// <summary>The size of each direction's buffer.</summary>
    public const int BufferSize = 16 * 1024;

    /// <summary>Relays between <paramref name="client"/> and <paramref name="upstream"/>.</summary>
    /// <param name="client">The client's socket; the caller disposes it.</param>
    /// <param name="upstream">The destination's socket; the caller disposes it.</param>
    /// <param name="idleTimeout">How long the tunnel may carry nothing.</param>
    /// <param name="time">The clock the idle timeout runs on.</param>
    /// <param name="stoppingToken">Cancelled when the server stops.</param>
    /// <returns>A task that ends with the tunnel and never fails.</returns>
    public static async Task RelayAsync(
        Socket client, Socket upstream, TimeSpan idleTimeout, TimeProvider time, CancellationToken stoppingToken)
    {
        using var watch = new IdleWatch(idleTimeout, time, stoppingToken);
        var toUpstream = PumpAsync(client, upstream, watch);
        var toClient = PumpAsync(upstream, client, watch);
        await toUpstream;
        await toClient;
    }

    /// <summary>Copies from <paramref name="source"/> to <paramref name="destination"/> until the source stops
    /// sending, then shuts down the destination's sending half.</summary>
    /// <returns>A task that never fails: a failure aborts the whole tunnel.</returns>
    private static async Task PumpAsync(Socket source, Socket destination, IdleWatch watch)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            var memory = buffer.AsMemory(0, BufferSize);
            while (true)
            {
                var read = await source.ReceiveAsync(memory, SocketFlags.None, watch.Token);
                if (read == 0)
                {
                    destination.Shutdown(SocketShutdown.Send);
                    return;
                }
                watch.Touch();
                await SendAllAsync(destination, memory[..read], watch.Token);
                watch.Touch();
            }
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            watch.Abort();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Sends all of <paramref name="data"/>.</summary>
    public static async ValueTask SendAllAsync(
        Socket socket, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        while (!data.IsEmpty)
        {
            var sent = await socket.SendAsync(data, SocketFlags.None, cancellationToken);
            data = data[sent..];
        }
    }
}
