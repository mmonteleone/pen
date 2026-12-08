using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Pen.Shared.Control;
using Pen.Shared.Egress;

namespace Pen.Proxy.Egress;

/// <summary>One client's request to the egress proxy, from its request head until its tunnel closes.</summary>
/// <remarks>
/// <para>One request per connection. The head must arrive whole within the request timeout and the size limit. A
/// CONNECT the policy allows gets a 200 and a tunnel to the destination, carrying any bytes the client sent after
/// its head first; anything else gets one answer and the connection closes.</para>
/// <para>After an answer that closes, the client's further bytes are read and dropped until it closes too or the
/// request timeout ends, so closing with unread bytes doesn't reset the connection before the client reads the
/// answer.</para>
/// <para>Whatever the client sends or does ends at most this connection.</para>
/// </remarks>
internal sealed partial class EgressConnection
{
    private readonly Socket _client;
    private readonly EgressHandler _handler;

    private EgressConnection(Socket client, EgressHandler handler)
    {
        _client = client;
        _handler = handler;
    }

    /// <summary>Serves an accepted connection until its request is answered or its tunnel closes, or the server
    /// stops, then closes it.</summary>
    /// <param name="client">The connection, which this disposes.</param>
    /// <param name="handler">What decides on its request.</param>
    /// <param name="stoppingToken">Cancelled when the server stops.</param>
    /// <returns>A task that never fails.</returns>
    public static async Task RunAsync(Socket client, EgressHandler handler, CancellationToken stoppingToken)
    {
        using (client)
        {
            try
            {
                await new EgressConnection(client, handler).ServeAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException
                or ObjectDisposedException)
            {
                // The client went away, or the server is stopping.
            }
            catch (Exception ex)
            {
                LogConnectionFailed(handler.Logger, ex);
            }
        }
    }

    private async Task ServeAsync(CancellationToken stoppingToken)
    {
        _client.NoDelay = true;
        await using var stream = new NetworkStream(_client, ownsSocket: false);
        var input = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
        try
        {
            await ServeAsync(input, stoppingToken);
        }
        finally
        {
            await input.CompleteAsync();
        }
    }

    private async Task ServeAsync(PipeReader input, CancellationToken stoppingToken)
    {
        var settings = _handler.Settings;
        using var deadline = new CancellationTokenSource(settings.RequestTimeout, _handler.Time);
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);

        ReadOnlySequence<byte> buffer;
        long headLength;
        while (true)
        {
            ReadResult result;
            try
            {
                result = await input.ReadAsync(reading.Token);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // The request timeout ended: no time is left to linger in.
                await AnswerAsync(ProxyResponses.RequestTimeout, stoppingToken);
                return;
            }
            buffer = result.Buffer;
            if (RequestHead.TryFindEnd(buffer, out headLength))
                break;
            if (buffer.Length > settings.MaxRequestHeaderBytes)
            {
                input.AdvanceTo(buffer.End);
                await AnswerAndCloseAsync(input, ProxyResponses.HeadersTooLarge, stoppingToken, reading.Token);
                return;
            }
            if (result.IsCompleted)
                return;
            input.AdvanceTo(buffer.Start, buffer.End);
        }

        if (headLength > settings.MaxRequestHeaderBytes)
        {
            input.AdvanceTo(buffer.End);
            await AnswerAndCloseAsync(input, ProxyResponses.HeadersTooLarge, stoppingToken, reading.Token);
            return;
        }
        var request = Inspect(buffer.Slice(0, headLength));
        // Bytes after the head stay buffered: a tunnel's first bytes, sent ahead of the 200.
        input.AdvanceTo(buffer.GetPosition(headLength));

        switch (request.Problem)
        {
            case RequestProblem.Malformed:
                await AnswerAndCloseAsync(input, ProxyResponses.BadRequest, stoppingToken, reading.Token);
                return;
            case RequestProblem.MethodNotAllowed:
                await AnswerAndCloseAsync(input, ProxyResponses.MethodNotAllowed, stoppingToken, reading.Token);
                return;
        }

        var opened = await _handler.OpenAsync(
            DescribeClient(), request.Host, request.Port, request.Ruling, stoppingToken);
        if (opened.Upstream is not { } upstream)
        {
            var answer = opened.Outcome == EgressOutcome.Refused
                ? ProxyResponses.Refused(request.Host, request.Port, opened.Reason)
                : ProxyResponses.Unreachable(request.Host, request.Port, opened.Reason);
            await AnswerAndCloseAsync(input, answer, stoppingToken, reading.Token);
            return;
        }

        using (upstream)
        {
            await Tunnel.SendAllAsync(_client, ProxyResponses.Established, stoppingToken);
            if (input.TryRead(out var early))
            {
                foreach (var segment in early.Buffer)
                    await Tunnel.SendAllAsync(upstream, segment, stoppingToken);
                input.AdvanceTo(early.Buffer.End);
            }
            await Tunnel.RelayAsync(_client, upstream, settings.IdleTimeout, _handler.Time, stoppingToken);
        }
    }

    /// <summary>Parses the request head and rules on what it asks for.</summary>
    /// <param name="head">The whole head, through its blank line.</param>
    private Request Inspect(in ReadOnlySequence<byte> head)
    {
        if (head.IsSingleSegment)
            return Inspect(head.FirstSpan);
        var length = (int)head.Length;
        var rented = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            head.CopyTo(rented);
            return Inspect(rented.AsSpan(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private Request Inspect(ReadOnlySpan<byte> head)
    {
        if (!RequestHead.TryParse(head, out var parsed))
            return new(RequestProblem.Malformed);
        // Only CONNECT is served: plain HTTP in absolute form would be forwarded from here.
        if (!parsed.IsConnect(head))
            return new(RequestProblem.MethodNotAllowed);
        var target = head[parsed.Target];
        if (!ConnectAuthority.TryParse(target, out var hostRange, out var port))
            return new(RequestProblem.Malformed);

        var host = target[hostRange];
        Span<char> name = stackalloc char[EgressHost.MaxLength];
        var ruling = _handler.Rule(host, port, name, out var nameLength);
        // The one string a request needs: the name to look up and report, or the host as sent.
        var hostText = nameLength > 0 ? new string(name[..nameLength]) : Encoding.ASCII.GetString(host);
        return new(RequestProblem.None, hostText, port, ruling);
    }

    /// <summary>Sends <paramref name="answer"/>, stops sending, and drops what the client still sends until it
    /// closes or <paramref name="lingerToken"/> is cancelled.</summary>
    /// <param name="input">The client's bytes.</param>
    /// <param name="answer">The answer.</param>
    /// <param name="stoppingToken">Cancelled when the server stops.</param>
    /// <param name="lingerToken">Cancelled at the request timeout or when the server stops.</param>
    private async Task AnswerAndCloseAsync(
        PipeReader input, ReadOnlyMemory<byte> answer, CancellationToken stoppingToken, CancellationToken lingerToken)
    {
        await AnswerAsync(answer, stoppingToken);
        while (true)
        {
            var result = await input.ReadAsync(lingerToken);
            input.AdvanceTo(result.Buffer.End);
            if (result.IsCompleted)
                return;
        }
    }

    /// <summary>Sends <paramref name="answer"/> and stops sending.</summary>
    private async Task AnswerAsync(ReadOnlyMemory<byte> answer, CancellationToken cancellationToken)
    {
        await Tunnel.SendAllAsync(_client, answer, cancellationToken);
        _client.Shutdown(SocketShutdown.Send);
    }

    private string DescribeClient()
    {
        if (_client.RemoteEndPoint is not IPEndPoint endpoint)
            return "";
        var address = endpoint.Address;
        return (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
    }

    [LoggerMessage(EventId = 41, Level = LogLevel.Warning, Message = "an egress connection failed")]
    private static partial void LogConnectionFailed(ILogger logger, Exception exception);

    /// <summary>What's wrong with a request before the policy sees it.</summary>
    private enum RequestProblem
    {
        None,
        Malformed,
        MethodNotAllowed,
    }

    /// <summary>What a request head asks for, and the policy's ruling on it.</summary>
    /// <param name="Problem">Why it can't be served, or <see cref="RequestProblem.None"/>.</param>
    /// <param name="Host">The host to report and, when allowed, to look up.</param>
    /// <param name="Port">The port.</param>
    /// <param name="Ruling">The policy's ruling.</param>
    private readonly record struct Request(
        RequestProblem Problem, string Host = "", int Port = 0, EgressRuling Ruling = default);
}
