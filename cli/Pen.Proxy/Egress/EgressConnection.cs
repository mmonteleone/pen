using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Pen.Shared.Control;
using Pen.Shared.Egress;

namespace Pen.Proxy.Egress;

/// <summary>One client's request to the egress proxy, from its request head until its tunnel closes or its response
/// has been relayed.</summary>
/// <remarks>
/// <para>One request per connection. The head must arrive whole within the request timeout and the size limit. A
/// CONNECT the policy allows gets a 200 and a tunnel to the destination, carrying any bytes the client sent after
/// its head first. A plain HTTP request for an http:// URL the policy allows is forwarded, and its response relayed
/// (<see cref="HttpForwarder"/>). Anything else gets one answer and the connection closes. Every answer is a
/// decision, published once.</para>
/// <para>A request no rule allows is held while a connection on the control channel answers asks
/// (<see cref="EgressAsks"/>), outside the request timeout, until something decides it: it then goes on under the
/// ruling its hold ended with, never the one it had before. A client that closes while held stops waiting, and is
/// refused.</para>
/// <para>After an answer that closes, the client's further bytes are read and dropped until it closes too or the
/// request timeout ends, counted afresh after a hold, so closing with unread bytes doesn't reset the connection
/// before the client reads the answer.</para>
/// <para>Whatever the client sends or does ends at most this connection.</para>
/// </remarks>
internal sealed partial class EgressConnection
{
    private readonly Socket _client;
    private readonly EgressHandler _handler;

    // A rented copy of the start of a head still arriving, for reporting it if it never arrives whole.
    private byte[]? _partialHead;
    private int _partialHeadLength;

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
            if (_partialHead is not null)
                ArrayPool<byte>.Shared.Return(_partialHead);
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
                RecordUnreadable(_partialHead.AsSpan(0, _partialHeadLength));
                await AnswerAsync(ProxyResponses.RequestTimeout, stoppingToken);
                return;
            }
            buffer = result.Buffer;
            if (RequestHead.TryFindEnd(buffer, out headLength))
                break;
            if (buffer.Length > settings.MaxRequestHeaderBytes)
            {
                RecordUnreadable(buffer);
                input.AdvanceTo(buffer.End);
                await AnswerAndCloseAsync(input, ProxyResponses.HeadersTooLarge, stoppingToken, reading.Token);
                return;
            }
            if (result.IsCompleted)
                return;
            KeepPartialHead(buffer);
            input.AdvanceTo(buffer.Start, buffer.End);
        }

        if (headLength > settings.MaxRequestHeaderBytes)
        {
            RecordUnreadable(buffer);
            input.AdvanceTo(buffer.End);
            await AnswerAndCloseAsync(input, ProxyResponses.HeadersTooLarge, stoppingToken, reading.Token);
            return;
        }
        var request = Inspect(buffer.Slice(0, headLength));
        // Bytes after the head stay buffered: a tunnel's first bytes, or a request's body.
        input.AdvanceTo(buffer.GetPosition(headLength));
        try
        {
            await ServeAsync(input, request, stoppingToken, reading.Token);
        }
        finally
        {
            if (request.Forward is { } forward)
                ArrayPool<byte>.Shared.Return(forward);
        }
    }

    private async Task ServeAsync(
        PipeReader input, Request request, CancellationToken stoppingToken, CancellationToken lingerToken)
    {
        if (request.Problem is { } problem)
        {
            _handler.RecordRefusal(DescribeClient(), request.Method, request.Host, request.Port, problem);
            var answer = problem == EgressReason.Unsupported ? ProxyResponses.Unsupported : ProxyResponses.BadRequest;
            await AnswerAndCloseAsync(input, answer, stoppingToken, lingerToken);
            return;
        }

        var ruling = request.Ruling;
        TimeSpan? held = null;
        if (MayHold(request))
            (ruling, held) = await HoldAsync(request, stoppingToken);
        var opened = await _handler.OpenAsync(
            DescribeClient(), request.Method, request.Host, request.Port, ruling, held, stoppingToken);
        if (opened.Upstream is not { } upstream)
        {
            var answer = opened.Outcome == EgressOutcome.Refused
                ? ProxyResponses.Refused(request.Host, request.Port, request.AllowedPort, opened.Reason)
                : ProxyResponses.Unreachable(request.Host, request.Port, opened.Reason);
            if (held is null)
            {
                await AnswerAndCloseAsync(input, answer, stoppingToken, lingerToken);
                return;
            }
            // The request timeout may have ended while the request was held: the linger gets one of its own.
            using var deadline = new CancellationTokenSource(_handler.Settings.RequestTimeout, _handler.Time);
            using var linger = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);
            await AnswerAndCloseAsync(input, answer, stoppingToken, linger.Token);
            return;
        }

        using (upstream)
        {
            if (request.Forward is { } forward)
            {
                var forwarder = new HttpForwarder(_client, input, upstream, _handler.Settings, _handler.Time);
                await forwarder.RunAsync(
                    forward.AsMemory(0, request.ForwardLength), request.Body, request.IsHead, stoppingToken);
            }
            else
            {
                await TunnelAsync(input, upstream, stoppingToken);
            }
        }
    }

    /// <summary>Tells whether <paramref name="request"/> may be held: nothing allows its host, and it has what it
    /// needs to go on if something does (a plain HTTP request, its rewritten head).</summary>
    private static bool MayHold(in Request request) =>
        request.Ruling is { Route: EgressRoute.Refuse, Reason: EgressReason.NotAllowed }
        && (request.AllowedPort == EgressRules.TunnelPort || request.Forward is not null);

    /// <summary>Holds the request while someone can answer, until something decides it or its client closes.
    /// </summary>
    /// <returns>The ruling to go on with, and how long it was held: null when it wasn't, and then the ruling is the
    /// policy in force's.</returns>
    private async ValueTask<(EgressRuling Ruling, TimeSpan? Held)> HoldAsync(
        Request request, CancellationToken stoppingToken)
    {
        // With nobody asking, a refusal costs this one read: nothing is described or timed.
        if (_handler.Asks.Askers == 0)
            return (request.Ruling, null);
        var time = _handler.Time;
        var started = time.GetTimestamp();
        var hold = _handler.Asks.TryHold(DescribeClient(), request.Method, request.Host, request.Port, out var ruling);
        if (hold is null)
            return (ruling, null);
        using var closed = new CancellationTokenSource();
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var watch = WatchForCloseAsync(closed, watching.Token);
        try
        {
            ruling = await hold.WaitAsync(closed.Token, stoppingToken);
        }
        finally
        {
            await watching.CancelAsync();
            await watch;
        }
        return (ruling, time.GetElapsedTime(started));
    }

    /// <summary>Cancels <paramref name="closed"/> if the client closes its side, or its connection fails, before
    /// <paramref name="token"/> is cancelled.</summary>
    /// <remarks>Peeks, so what the client sends stays for whoever reads it next. A client that sends more stops the
    /// watch: what it sent hides its close.</remarks>
    /// <returns>A task that never fails.</returns>
    private async Task WatchForCloseAsync(CancellationTokenSource closed, CancellationToken token)
    {
        var peeked = new byte[1];
        try
        {
            if (await _client.ReceiveAsync(peeked, SocketFlags.Peek, token) == 0)
                await closed.CancelAsync();
        }
        catch (SocketException)
        {
            await closed.CancelAsync();
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The hold is over.
        }
    }

    /// <summary>Answers a CONNECT with a 200 and relays until the tunnel closes.</summary>
    private async Task TunnelAsync(PipeReader input, Socket upstream, CancellationToken stoppingToken)
    {
        using var watch = new IdleWatch(_handler.Settings.IdleTimeout, _handler.Time, stoppingToken);
        await Tunnel.SendAllAsync(_client, ProxyResponses.Established, watch.Token);
        if (input.TryRead(out var early))
        {
            foreach (var segment in early.Buffer)
                await Tunnel.SendAllAsync(upstream, segment, watch.Token);
            input.AdvanceTo(early.Buffer.End);
            watch.Touch();
        }
        await Tunnel.RelayAsync(_client, upstream, watch);
    }

    /// <summary>Copies the start of a head that hasn't arrived whole, in case it never does.</summary>
    private void KeepPartialHead(in ReadOnlySequence<byte> buffer)
    {
        _partialHead ??= ArrayPool<byte>.Shared.Rent(ReportedText.MaxRequestLineBytes);
        _partialHeadLength = (int)Math.Min(buffer.Length, ReportedText.MaxRequestLineBytes);
        buffer.Slice(0, _partialHeadLength).CopyTo(_partialHead);
    }

    /// <summary>Publishes the refusal of a request whose head couldn't be read whole.</summary>
    /// <param name="buffer">What the client sent of it.</param>
    private void RecordUnreadable(in ReadOnlySequence<byte> buffer)
    {
        var (method, target) = ReportedText.ReadRequestLine(buffer);
        _handler.RecordRefusal(DescribeClient(), method, target, 0, EgressReason.Malformed);
    }

    /// <inheritdoc cref="RecordUnreadable(in ReadOnlySequence{byte})"/>
    private void RecordUnreadable(ReadOnlySpan<byte> buffer)
    {
        var (method, target) = ReportedText.ReadRequestLine(buffer);
        _handler.RecordRefusal(DescribeClient(), method, target, 0, EgressReason.Malformed);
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
        {
            var (method, target) = ReportedText.ReadRequestLine(head);
            return Request.Refused(EgressReason.Malformed, method, target);
        }
        if (parsed.IsConnect(head))
            return InspectConnect(head[parsed.Target]);
        return InspectHttp(head, parsed);
    }

    private Request InspectConnect(ReadOnlySpan<byte> target)
    {
        if (!ConnectAuthority.TryParse(target, out var hostRange, out var port))
            return Request.Refused(EgressReason.Malformed, ReportedText.Connect, ReportedText.Host(target));

        var host = target[hostRange];
        Span<char> name = stackalloc char[EgressHost.MaxLength];
        var ruling = _handler.Rule(host, port, EgressRules.TunnelPort, name, out var nameLength);
        return new Request
        {
            Method = ReportedText.Connect,
            Host = DescribeHost(host, name[..nameLength]),
            Port = port,
            AllowedPort = EgressRules.TunnelPort,
            Ruling = ruling,
        };
    }

    private Request InspectHttp(ReadOnlySpan<byte> head, in RequestHead parsed)
    {
        var method = ReportedText.Method(head[parsed.Method]);
        var target = head[parsed.Target];
        var form = HttpTarget.Parse(target, out var http);
        if (form != HttpTargetForm.Http)
        {
            var reason = form == HttpTargetForm.Unsupported ? EgressReason.Unsupported : EgressReason.Malformed;
            return Request.Refused(reason, method, ReportedText.Host(target));
        }

        var host = target[http.Host];
        Span<char> name = stackalloc char[EgressHost.MaxLength];
        var ruling = _handler.Rule(host, http.Port, EgressRules.HttpPort, name, out var nameLength);
        var request = new Request
        {
            Method = method,
            Host = DescribeHost(host, name[..nameLength]),
            Port = http.Port,
            AllowedPort = EgressRules.HttpPort,
            Ruling = ruling,
        };
        // A refusal needs no head to forward, unless it may be held and then let through.
        if (ruling.Route == EgressRoute.Refuse
            && (ruling.Reason != EgressReason.NotAllowed || _handler.Asks.Askers == 0))
        {
            return request;
        }

        var forward = ArrayPool<byte>.Shared.Rent(head.Length + RequestRewriter.MaxGrowth);
        if (!RequestRewriter.TryRewrite(head, parsed, http, name[..nameLength], forward, out var rewritten))
        {
            ArrayPool<byte>.Shared.Return(forward);
            // One nothing allows is refused for that, as it would be with nobody asking; it just can't be held.
            return ruling.Route == EgressRoute.Refuse ? request : request with { Problem = EgressReason.Malformed };
        }
        return request with
        {
            Forward = forward,
            ForwardLength = rewritten.Length,
            Body = rewritten.Body,
            IsHead = parsed.IsHead(head),
        };
    }

    /// <summary>Makes the one string a request needs: the name to look up and report, or the host as sent.</summary>
    private static string DescribeHost(ReadOnlySpan<byte> host, ReadOnlySpan<char> name) =>
        name.IsEmpty ? ReportedText.Host(host) : new string(name);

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

    /// <summary>What a request head asks for, and the policy's ruling on it.</summary>
    private readonly record struct Request
    {
        /// <summary>Gets why it's refused before the policy rules: <see cref="EgressReason.Malformed"/> or
        /// <see cref="EgressReason.Unsupported"/>; null when the ruling stands.</summary>
        public EgressReason? Problem { get; init; }

        /// <summary>Gets the method as reported.</summary>
        public required string Method { get; init; }

        /// <summary>Gets the host to report and, when allowed, to look up.</summary>
        public required string Host { get; init; }

        /// <summary>Gets the port, 0 when it isn't known.</summary>
        public int Port { get; init; }

        /// <summary>Gets the only port the request's kind may reach.</summary>
        public int AllowedPort { get; init; }

        /// <summary>Gets the policy's ruling.</summary>
        public EgressRuling Ruling { get; init; }

        /// <summary>Gets the rented buffer holding a plain HTTP request's rewritten head, which the connection
        /// returns to the pool; null for a CONNECT.</summary>
        public byte[]? Forward { get; init; }

        /// <summary>Gets the rewritten head's length in <see cref="Forward"/>.</summary>
        public int ForwardLength { get; init; }

        /// <summary>Gets how a plain HTTP request's body is framed.</summary>
        public BodyFraming Body { get; init; }

        /// <summary>Gets whether a plain HTTP request is a HEAD.</summary>
        public bool IsHead { get; init; }

        /// <summary>Makes a request refused before the policy rules.</summary>
        public static Request Refused(EgressReason problem, string method, string host) =>
            new() { Problem = problem, Method = method, Host = host };
    }
}
