using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Shared.Control;

namespace Pen.Proxy.Egress;

/// <summary>Resolves an allowed host, vets its addresses where the route asks, and connects to one of them.
/// </summary>
/// <remarks>
/// It connects only to the addresses it resolved and vetted, never resolving again, so what open egress checked is
/// what it reaches. Resolving and connecting share one deadline, the connect timeout.
/// </remarks>
internal sealed class EgressDialer(
    IOptions<ProxyOptions> options, IHostResolver resolver, IUpstreamConnector connector, TimeProvider time)
{
    private readonly TimeSpan _timeout = options.Value.Egress.ConnectTimeout;

    /// <summary>Opens a connection to <paramref name="name"/> on <paramref name="port"/>, if the route allows.
    /// </summary>
    /// <param name="name">The normalized host name the policy ruled on.</param>
    /// <param name="port">The port.</param>
    /// <param name="route">The policy's route: <see cref="EgressRoute.AnyAddress"/> or
    /// <see cref="EgressRoute.PublicAddresses"/>.</param>
    /// <param name="stoppingToken">Cancelled when the server stops.</param>
    /// <returns>The connection and <see cref="EgressOutcome.Allowed"/>; or no connection, refused when open egress
    /// can't vouch for the host's addresses, and otherwise unreachable.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="stoppingToken"/> was cancelled.</exception>
    public async ValueTask<DialResult> DialAsync(
        string name, int port, EgressRoute route, CancellationToken stoppingToken)
    {
        using var deadline = new CancellationTokenSource(_timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);
        var allowance = route == EgressRoute.PublicAddresses ? EgressReason.OpenEgress : EgressReason.NamedAllow;

        IPAddress[] addresses;
        try
        {
            addresses = await resolver.ResolveAsync(name, linked.Token);
        }
        catch (SocketException)
        {
            addresses = [];
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // The connect timeout ended during the lookup.
            addresses = [];
        }
        if (addresses.Length == 0)
        {
            // Open egress can't vouch for addresses it never saw.
            if (route == EgressRoute.PublicAddresses)
                return Refused(EgressReason.Unresolved);
            return Unreachable(deadline.IsCancellationRequested ? EgressReason.Timeout : EgressReason.Unresolved);
        }

        if (route == EgressRoute.PublicAddresses)
        {
            foreach (var address in addresses)
            {
                if (PrivateAddresses.IsPrivate(address))
                    return Refused(EgressReason.PrivateAddress);
            }
        }

        foreach (var address in addresses)
        {
            try
            {
                // A dual-stack socket would reach an IPv4-mapped address's IPv4 address, which is what was vetted.
                var vetted = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
                var upstream = await connector.ConnectAsync(new IPEndPoint(vetted, port), linked.Token);
                return new(upstream, EgressOutcome.Allowed, allowance);
            }
            catch (SocketException)
            {
                // Try the next address.
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                return Unreachable(EgressReason.Timeout);
            }
        }
        return Unreachable(EgressReason.ConnectFailed);
    }

    private static DialResult Refused(EgressReason reason) => new(null, EgressOutcome.Refused, reason);

    private static DialResult Unreachable(EgressReason reason) => new(null, EgressOutcome.Unreachable, reason);
}

/// <summary>What <see cref="EgressDialer.DialAsync"/> got.</summary>
/// <param name="Upstream">The connection, when <paramref name="Outcome"/> is <see cref="EgressOutcome.Allowed"/>;
/// the caller disposes it.</param>
/// <param name="Outcome">Whether it connected, or why not.</param>
/// <param name="Reason">The allowance it connected under, or the refusal's or failure's reason.</param>
internal readonly record struct DialResult(Socket? Upstream, EgressOutcome Outcome, EgressReason Reason);
