using System.Net;
using System.Net.Sockets;

namespace Pen.Proxy.Tests;

/// <summary>A loopback server standing in for a destination: it accepts connections for the test to drive.</summary>
internal sealed class TestUpstream : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly Socket _listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

    public TestUpstream()
    {
        _listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        _listener.Listen(16);
        EndPoint = (IPEndPoint)_listener.LocalEndPoint!;
    }

    /// <summary>Gets where it listens.</summary>
    public IPEndPoint EndPoint { get; }

    /// <summary>Accepts the next connection, waiting at most the test's patience.</summary>
    public async Task<Socket> AcceptAsync() =>
        await _listener.AcceptAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(Patience, TestContext.Current.CancellationToken);

    public void Dispose() => _listener.Dispose();
}
