using System.Globalization;
using System.Text;
using Pen.Shared.Control;
using Pen.Shared.Egress;

namespace Pen.Proxy.Egress;

/// <summary>The egress proxy's answers to its clients, as the bytes it sends.</summary>
/// <remarks>Every answer but <see cref="Established"/> closes the connection, and says so.</remarks>
internal static class ProxyResponses
{
    /// <summary>Gets the answer to a CONNECT whose tunnel is open.</summary>
    public static ReadOnlyMemory<byte> Established { get; } = "HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray();

    /// <summary>Gets the answer to a request that isn't well formed HTTP/1.x.</summary>
    public static ReadOnlyMemory<byte> BadRequest { get; } =
        Create(400, "Bad Request", "Pen's proxy couldn't read the request.\n");

    /// <summary>Gets the answer to a well-formed request the proxy doesn't serve: neither a CONNECT nor an http://
    /// URL.</summary>
    public static ReadOnlyMemory<byte> Unsupported { get; } = Create(
        400,
        "Bad Request",
        "Pen's proxy serves CONNECT host:443 for HTTPS, and absolute http:// URLs for plain HTTP.\n");

    /// <summary>Gets the answer when the destination sent no response the proxy could forward.</summary>
    public static ReadOnlyMemory<byte> BadGateway { get; } =
        Create(502, "Bad Gateway", "Pen's proxy got no usable response from the destination.\n");

    /// <summary>Gets the answer to a request head longer than the limit.</summary>
    public static ReadOnlyMemory<byte> HeadersTooLarge { get; } =
        Create(431, "Request Header Fields Too Large", "Pen's proxy refused the request: its headers are too long.\n");

    /// <summary>Gets the answer to a client that didn't send its whole request head in time.</summary>
    public static ReadOnlyMemory<byte> RequestTimeout { get; } =
        Create(408, "Request Timeout", "Pen's proxy gave up waiting for the request.\n");

    /// <summary>Makes the answer to a client over the connection limit.</summary>
    /// <param name="limit">How many clients the proxy serves at once.</param>
    public static byte[] Busy(int limit) => Create(
        503,
        "Service Unavailable",
        string.Create(CultureInfo.InvariantCulture, $"Pen's proxy is serving its limit of {limit} connections.\n"));

    /// <summary>Makes the 403 for a refused request, naming the host and what would change the answer.</summary>
    /// <param name="host">The host as <see cref="EgressDecided.Host"/> has it: visible ASCII.</param>
    /// <param name="port">The port.</param>
    /// <param name="allowedPort">The only port the request's kind may reach.</param>
    /// <param name="reason">Why it was refused.</param>
    public static byte[] Refused(string host, int port, int allowedPort, EgressReason reason)
    {
        var why = reason switch
        {
            EgressReason.Port when allowedPort == EgressRules.HttpPort =>
                $"Pen allows only port {EgressRules.HttpPort} for plain HTTP through its proxy.\n",
            EgressReason.Port => $"Pen allows only port {EgressRules.TunnelPort} for HTTPS through its proxy.\n",
            EgressReason.IpLiteral => "Pen never allows an IP address. Ask for the host by name.\n",
            EgressReason.InvalidName => "That isn't a host name.\n",
            EgressReason.Denied => "It's denied, and deny beats allow.\n",
            // No pen allow line: a rule would let through only a name that resolves privately, which open egress
            // keeps out on purpose, so the CLI doesn't offer one either.
            EgressReason.PrivateAddress => "It resolves to a private address, which open egress refuses.\n",
            EgressReason.Unresolved => "It doesn't resolve, and open egress reaches only names that do.\n",
            _ => "It isn't allowed.\n" + AllowLine(host),
        };
        return Create(403, "Forbidden", $"Pen's proxy refused {FormatDestination(host, port)}. {why}");
    }

    /// <summary>Makes the line suggesting <c>pen allow</c>, or nothing for a host <c>pen allow</c> rejects, such as a
    /// single-label name or one with an underscore.</summary>
    private static string AllowLine(string host) =>
        EgressDomains.IsValidDomain(host) ? $"To allow it, run on the host: pen allow {host}\n" : "";

    /// <summary>Makes the 503 for an allowed destination the proxy couldn't reach.</summary>
    /// <param name="host">The host name.</param>
    /// <param name="port">The port.</param>
    /// <param name="reason">Why it couldn't.</param>
    public static byte[] Unreachable(string host, int port, EgressReason reason)
    {
        var why = reason switch
        {
            EgressReason.Unresolved => "it doesn't resolve",
            EgressReason.Timeout => "it took too long",
            _ => "the connection failed",
        };
        return Create(
            503, "Service Unavailable", $"Pen's proxy couldn't reach {FormatDestination(host, port)}: {why}.\n");
    }

    private static string FormatDestination(string host, int port) =>
        string.Create(CultureInfo.InvariantCulture, $"{host}:{port}");

    private static byte[] Create(int status, string phrase, string body, string headers = "")
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var head = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 {status} {phrase}\r\n{headers}Content-Type: text/plain; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
        return [.. Encoding.ASCII.GetBytes(head), .. bodyBytes];
    }
}
