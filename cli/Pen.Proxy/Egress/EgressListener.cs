using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Health;
using Pen.Proxy.Hosting;
using Pen.Shared.Control;

namespace Pen.Proxy.Egress;

/// <summary>Listens for the agent's proxy connections and serves each on its own, up to the connection limit.
/// </summary>
/// <remarks>A connection over the limit gets a 503 at once and is closed, so a burst never queues. Stopping closes
/// the listener, ends every ask, then closes every connection, and waits for them.</remarks>
internal sealed partial class EgressListener(
    IOptions<ProxyOptions> options,
    EgressHandler handler,
    ProxyMetrics metrics,
    Readiness readiness,
    ILogger<EgressListener> logger) : ProxyService(EgressProxy.ComponentName, readiness)
{
    private readonly EgressOptions _settings = options.Value.Egress;
    private readonly byte[] _busy = ProxyResponses.Busy(options.Value.Egress.MaxConnections);
    private IPEndPoint? _localEndPoint;

    /// <summary>Gets the address and port it listens on, once it's ready; null before.</summary>
    public IPEndPoint? LocalEndPoint => Volatile.Read(ref _localEndPoint);

    protected override async Task ServeAsync(CancellationToken stoppingToken)
    {
        using var listener = Listen();
        var endpoint = (IPEndPoint)listener.LocalEndPoint!;
        Volatile.Write(ref _localEndPoint, endpoint);
        LogListening(logger, endpoint);
        Readiness.Report(Component, HealthState.Ready, null);
        // Touched only by this loop. Connection tasks never fail.
        List<Task> connections = [];
        try
        {
            while (true)
            {
                var socket = await listener.AcceptAsync(stoppingToken);
                connections.RemoveAll(static connection => connection.IsCompleted);
                if (connections.Count >= _settings.MaxConnections)
                {
                    await RefuseAsync(socket, stoppingToken);
                    continue;
                }
                metrics.EgressConnections.Add(1);
                connections.Add(EgressConnection.RunAsync(socket, handler, stoppingToken));
            }
        }
        finally
        {
            listener.Dispose();
            // Held requests are refused at once, so none waits out its ask.
            handler.Asks.StopAll();
            // Each ends once the stop cancels it.
            await Task.WhenAll(connections);
        }
    }

    private Socket Listen()
    {
        var address = _settings.ListenAddress == ProxyConfigFile.InternalNetwork
            ? InternalAddress.Select(ReadInterfaces())
            : IPAddress.Parse(_settings.ListenAddress);
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (address.Equals(IPAddress.IPv6Any))
                socket.DualMode = true;
            socket.Bind(new IPEndPoint(address, _settings.Port));
            socket.Listen(_settings.MaxConnections);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Reads the container's network interfaces, for <see cref="InternalAddress"/>.</summary>
    /// <remarks>On Linux a gateway is a route through one on the interface (/proc/net/route).</remarks>
    private static List<NetworkInterfaceAddresses> ReadInterfaces()
    {
        List<NetworkInterfaceAddresses> found = [];
        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            var properties = networkInterface.GetIPProperties();
            found.Add(new(
                networkInterface.Name,
                networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback,
                properties.GatewayAddresses.Count > 0,
                [.. properties.UnicastAddresses.Select(unicast => unicast.Address)]));
        }
        return found;
    }

    /// <summary>Tells a connection over the limit so, and closes it.</summary>
    private async Task RefuseAsync(Socket socket, CancellationToken stoppingToken)
    {
        using (socket)
        {
            metrics.EgressBusy.Add(1);
            LogBusy(logger, _settings.MaxConnections);
            try
            {
                // A few bytes into an empty socket buffer: this doesn't wait on the client.
                await socket.SendAsync(_busy, SocketFlags.None, stoppingToken);
                socket.Shutdown(SocketShutdown.Send);
            }
            catch (SocketException)
            {
                // It went away first.
            }
        }
    }

    [LoggerMessage(EventId = 40, Level = LogLevel.Information, Message = "egress proxy listening on {EndPoint}")]
    private static partial void LogListening(ILogger logger, IPEndPoint endPoint);

    [LoggerMessage(EventId = 42, Level = LogLevel.Warning,
        Message = "refused an egress connection: {Limit} are open already")]
    private static partial void LogBusy(ILogger logger, int limit);
}
