using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;
using Pen.Proxy.Configuration;

namespace Pen.Proxy.Egress;

/// <summary>Forwards one plain HTTP request to its destination and relays the response to the client.</summary>
/// <remarks>
/// <para>The request's head has already been rewritten (<see cref="RequestRewriter"/>). Its body is streamed by its
/// Content-Length, or chunk by chunk, each chunk written afresh and the trailer dropped, so the destination reads
/// exactly the framing that was checked. The response comes back as it was sent but for its hop-by-hop fields
/// (<see cref="ResponseRewriter"/>), interim 1xx responses first, until its framing ends or the destination closes.
/// The request body and the response flow at once, so <c>Expect: 100-continue</c> works.</para>
/// <para>Once the response has ended, the destination's connection is closed, the client's sending half is shut
/// down, and what the client still sends is read and dropped until it closes or the request timeout ends. A
/// destination that closes or answers garbage before its response starts gets the client a 502; a request body
/// that's malformed, or that the client stops sending before it's whole, ends both connections, with a 400 if no
/// response has started.</para>
/// </remarks>
internal sealed class HttpForwarder
{
    /// <summary>The most a chunk's framing adds to its data, with room for the last chunk.</summary>
    private const int ChunkOverhead = 32;

    private static ReadOnlySpan<byte> LineEnd => "\r\n"u8;

    private readonly Socket _client;
    private readonly PipeReader _clientInput;
    private readonly Socket _upstream;
    private readonly EgressOptions _settings;
    private readonly TimeProvider _time;

    // Set once the response has ended or the destination has failed: the request's remaining bytes are dropped.
    private int _discarding;

    // Set once any response bytes have been sent to the client, after which only closing can report a failure.
    private int _responseStarted;

    /// <summary>Prepares to forward a request between <paramref name="client"/> and <paramref name="upstream"/>.
    /// </summary>
    /// <param name="client">The client's socket; the caller disposes it.</param>
    /// <param name="clientInput">The client's bytes after the request head.</param>
    /// <param name="upstream">The destination's socket; the caller disposes it, and this may dispose it first.
    /// </param>
    /// <param name="settings">The limits and timeouts.</param>
    /// <param name="time">The clock.</param>
    public HttpForwarder(
        Socket client, PipeReader clientInput, Socket upstream, EgressOptions settings, TimeProvider time)
    {
        _client = client;
        _clientInput = clientInput;
        _upstream = upstream;
        _settings = settings;
        _time = time;
    }

    private bool IsDiscarding => Volatile.Read(ref _discarding) != 0;

    private bool HasResponseStarted => Volatile.Read(ref _responseStarted) != 0;

    /// <summary>Sends the request and relays its response, then closes the client's sending half.</summary>
    /// <param name="head">The rewritten request head.</param>
    /// <param name="body">How the request's body is framed.</param>
    /// <param name="forHeadRequest">Whether the request is a HEAD, whose response has no body.</param>
    /// <param name="stoppingToken">Cancelled when the server stops.</param>
    /// <exception cref="OperationCanceledException"><paramref name="stoppingToken"/> was cancelled.</exception>
    public async Task RunAsync(
        ReadOnlyMemory<byte> head, BodyFraming body, bool forHeadRequest, CancellationToken stoppingToken)
    {
        using var watch = new IdleWatch(_settings.IdleTimeout, _time, stoppingToken);
        using var requestCancel = CancellationTokenSource.CreateLinkedTokenSource(watch.Token);
        var request = Task.FromResult(RequestEnd.Complete);
        try
        {
            ResponseEnd response;
            try
            {
                await SendAsync(_upstream, head, watch);
                request = SendBodyAsync(body, watch, requestCancel.Token);
                response = await RelayResponseAsync(forHeadRequest, watch);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                response = ResponseEnd.Failed;
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // Idle for too long, or the request's body failed.
                response = ResponseEnd.Aborted;
            }
            await FinishAsync(response, request, stoppingToken);
        }
        finally
        {
            await requestCancel.CancelAsync();
            await request;
        }
    }

    /// <summary>Answers or closes as the response's end calls for, and lets the client finish sending.</summary>
    private async Task FinishAsync(ResponseEnd response, Task<RequestEnd> request, CancellationToken stoppingToken)
    {
        if (response == ResponseEnd.Aborted)
        {
            if (await request == RequestEnd.Malformed && !HasResponseStarted)
                await AnswerAsync(ProxyResponses.BadRequest, stoppingToken);
            return;
        }
        Volatile.Write(ref _discarding, 1);
        // The destination has nothing more to give: let it go now rather than after the client.
        _upstream.Dispose();
        if (response == ResponseEnd.Failed)
        {
            if (HasResponseStarted)
                return;
            await AnswerAsync(ProxyResponses.BadGateway, stoppingToken);
        }
        else
        {
            _client.Shutdown(SocketShutdown.Send);
        }

        // Closing with the client's bytes unread could reset the connection before it reads the response.
        using var lingerEnd = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        await Task.WhenAny(request, Task.Delay(_settings.RequestTimeout, _time, lingerEnd.Token));
        await lingerEnd.CancelAsync();
    }

    /// <summary>Sends <paramref name="answer"/> to the client, within the request timeout, and stops sending.
    /// </summary>
    private async Task AnswerAsync(ReadOnlyMemory<byte> answer, CancellationToken stoppingToken)
    {
        using var deadline = new CancellationTokenSource(_settings.RequestTimeout, _time);
        using var sending = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, deadline.Token);
        await Tunnel.SendAllAsync(_client, answer, sending.Token);
        _client.Shutdown(SocketShutdown.Send);
    }

    /// <summary>Streams the request's body to the destination, then reads and drops what the client sends until it
    /// closes.</summary>
    /// <returns>How the request ended; a task that never fails. A malformed or unfinished body aborts
    /// <paramref name="watch"/> unless the response has already ended.</returns>
    private async Task<RequestEnd> SendBodyAsync(BodyFraming body, IdleWatch watch, CancellationToken token)
    {
        try
        {
            var end = body.Kind switch
            {
                BodyKind.Length => await SendLengthAsync(body.Length, watch, token),
                BodyKind.Chunked => await SendChunksAsync(watch, token),
                _ => RequestEnd.Complete,
            };
            if (end != RequestEnd.Complete)
            {
                if (!IsDiscarding)
                    watch.Abort();
                return end;
            }
            while (true)
            {
                var result = await _clientInput.ReadAsync(token);
                _clientInput.AdvanceTo(result.Buffer.End);
                if (result.IsCompleted)
                    return RequestEnd.Complete;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException
            or ObjectDisposedException)
        {
            return RequestEnd.Cancelled;
        }
    }

    private async Task<RequestEnd> SendLengthAsync(long length, IdleWatch watch, CancellationToken token)
    {
        var remaining = length;
        while (remaining > 0)
        {
            var result = await _clientInput.ReadAsync(token);
            watch.Touch();
            var data = result.Buffer.Slice(0, Math.Min(remaining, result.Buffer.Length));
            await SendUpstreamAsync(data, watch);
            remaining -= data.Length;
            _clientInput.AdvanceTo(data.End);
            if (remaining > 0 && result.IsCompleted)
                return RequestEnd.ClientClosed;
        }
        return RequestEnd.Complete;
    }

    private async Task<RequestEnd> SendChunksAsync(IdleWatch watch, CancellationToken token)
    {
        var chunked = new ChunkedBody(_settings.MaxRequestHeaderBytes);
        var output = ArrayPool<byte>.Shared.Rent(Tunnel.BufferSize + ChunkOverhead);
        try
        {
            while (true)
            {
                var result = await _clientInput.ReadAsync(token);
                watch.Touch();
                var buffer = result.Buffer;
                var step = Encode(ref chunked, buffer, output, out var consumed, out var written);
                if (step == ChunkStep.Malformed)
                {
                    _clientInput.AdvanceTo(consumed);
                    return RequestEnd.Malformed;
                }
                if (written > 0)
                    await SendUpstreamAsync(new ReadOnlySequence<byte>(output, 0, written), watch);
                if (step == ChunkStep.End)
                {
                    _clientInput.AdvanceTo(consumed);
                    return RequestEnd.Complete;
                }
                if (step == ChunkStep.Data)
                {
                    // The output filled up: encode the rest of what's buffered before reading more.
                    _clientInput.AdvanceTo(consumed);
                    continue;
                }
                if (result.IsCompleted)
                    return RequestEnd.ClientClosed;
                _clientInput.AdvanceTo(consumed, buffer.End);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(output);
        }
    }

    /// <summary>Reads chunks from <paramref name="input"/> and writes each piece of data to
    /// <paramref name="output"/> as a chunk of its own, with the last chunk once the body ends.</summary>
    /// <param name="chunked">The body's state.</param>
    /// <param name="input">The client's bytes.</param>
    /// <param name="output">Where the chunks are written.</param>
    /// <param name="consumed">How far <paramref name="input"/> was read.</param>
    /// <param name="written">How much of <paramref name="output"/> was written.</param>
    /// <returns><see cref="ChunkStep.Data"/> when <paramref name="output"/> is full and more is buffered; otherwise
    /// what <see cref="ChunkedBody.Read"/> found last.</returns>
    private static ChunkStep Encode(
        ref ChunkedBody chunked, in ReadOnlySequence<byte> input, Span<byte> output, out SequencePosition consumed,
        out int written)
    {
        var reader = new SequenceReader<byte>(input);
        var writer = new SpanWriter(output);
        var step = ChunkStep.Data;
        while (true)
        {
            var room = output.Length - writer.Written - ChunkOverhead;
            if (room <= 0)
                break;
            step = chunked.Read(ref reader, room, out var data);
            if (step != ChunkStep.Data)
                break;
            writer.WriteHex(data.Length);
            writer.Write(LineEnd);
            foreach (var segment in data)
                writer.Write(segment.Span);
            writer.Write(LineEnd);
        }
        if (step == ChunkStep.End)
            writer.Write("0\r\n\r\n"u8);
        consumed = reader.Position;
        written = writer.Written;
        return step;
    }

    /// <summary>Sends request bytes to the destination, unless it has failed or answered already.</summary>
    private async Task SendUpstreamAsync(ReadOnlySequence<byte> data, IdleWatch watch)
    {
        if (IsDiscarding)
            return;
        try
        {
            await SendAsync(_upstream, data, watch);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // The destination stopped reading, or its response has ended: that response, or its absence, says the
            // rest.
            Volatile.Write(ref _discarding, 1);
        }
    }

    /// <summary>Relays response heads, any interim ones and then the final one, and the final one's body.</summary>
    /// <returns>Whether the response ended by its framing (or the destination closing an unframed body), or failed.
    /// </returns>
    private async Task<ResponseEnd> RelayResponseAsync(bool forHeadRequest, IdleWatch watch)
    {
        var input = PipeReader.Create(new NetworkStream(_upstream, ownsSocket: false));
        try
        {
            while (true)
            {
                var framing = await RelayHeadAsync(input, forHeadRequest, watch);
                if (framing is not { } body)
                    return ResponseEnd.Failed;
                if (body.Kind == BodyKind.Interim)
                    continue;
                return await RelayBodyAsync(input, body, watch) ? ResponseEnd.Complete : ResponseEnd.Failed;
            }
        }
        finally
        {
            await input.CompleteAsync();
        }
    }

    /// <summary>Reads one response head, and sends the client its rewritten form.</summary>
    /// <returns>How its body is framed; null when the destination closed first or sent a head that's too long or
    /// can't be forwarded.</returns>
    private async Task<BodyFraming?> RelayHeadAsync(PipeReader input, bool forHeadRequest, IdleWatch watch)
    {
        var limit = _settings.MaxResponseHeaderBytes;
        ReadOnlySequence<byte> buffer;
        long headLength;
        while (true)
        {
            var result = await input.ReadAsync(watch.Token);
            watch.Touch();
            buffer = result.Buffer;
            if (RequestHead.TryFindEnd(buffer, out headLength))
                break;
            if (buffer.Length > limit || result.IsCompleted)
                return null;
            input.AdvanceTo(buffer.Start, buffer.End);
        }
        if (headLength > limit)
            return null;

        var length = (int)headLength;
        var rented = ArrayPool<byte>.Shared.Rent(length * 2 + ResponseRewriter.MaxGrowth);
        try
        {
            if (!TryRewriteHead(buffer.Slice(0, length), forHeadRequest, rented, out var rewritten))
                return null;
            input.AdvanceTo(buffer.GetPosition(length));
            Volatile.Write(ref _responseStarted, 1);
            await SendAsync(_client, new ReadOnlySequence<byte>(rented, length, rewritten.Length), watch);
            return rewritten.Body;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>Copies <paramref name="head"/> to the start of <paramref name="buffer"/> and writes its rewritten
    /// form right after it.</summary>
    private static bool TryRewriteHead(
        in ReadOnlySequence<byte> head, bool forHeadRequest, byte[] buffer, out RewrittenHead rewritten)
    {
        var length = (int)head.Length;
        head.CopyTo(buffer);
        return ResponseRewriter.TryRewrite(
            buffer.AsSpan(0, length), forHeadRequest, buffer.AsSpan(length), out rewritten);
    }

    /// <summary>Relays the response's body as it came.</summary>
    /// <returns>Whether it ended as framed: false when the destination closed first or sent malformed chunks.
    /// </returns>
    private async Task<bool> RelayBodyAsync(PipeReader input, BodyFraming body, IdleWatch watch)
    {
        var chunked = new ChunkedBody(_settings.MaxResponseHeaderBytes);
        var remaining = body.Length;
        while (body.Kind != BodyKind.None)
        {
            if (body.Kind == BodyKind.Length && remaining == 0)
                break;
            var result = await input.ReadAsync(watch.Token);
            watch.Touch();
            var buffer = result.Buffer;
            switch (body.Kind)
            {
                case BodyKind.Length:
                    {
                        var data = buffer.Slice(0, Math.Min(remaining, buffer.Length));
                        await SendAsync(_client, data, watch);
                        remaining -= data.Length;
                        input.AdvanceTo(data.End);
                        if (remaining > 0 && result.IsCompleted)
                            return false;
                        break;
                    }
                case BodyKind.Chunked:
                    {
                        var step = Scan(ref chunked, buffer, out var consumed);
                        await SendAsync(_client, buffer.Slice(0, consumed), watch);
                        input.AdvanceTo(consumed, buffer.End);
                        if (step == ChunkStep.End)
                            return true;
                        if (step == ChunkStep.Malformed || result.IsCompleted)
                            return false;
                        break;
                    }
                default:
                    {
                        await SendAsync(_client, buffer, watch);
                        input.AdvanceTo(buffer.End);
                        if (result.IsCompleted)
                            return true;
                        break;
                    }
            }
        }
        return true;
    }

    /// <summary>Reads chunks from <paramref name="input"/> as far as they go.</summary>
    /// <param name="chunked">The body's state.</param>
    /// <param name="input">The destination's bytes.</param>
    /// <param name="consumed">How far the body reaches in <paramref name="input"/>.</param>
    /// <returns><see cref="ChunkStep.End"/>, <see cref="ChunkStep.NeedMore"/> or
    /// <see cref="ChunkStep.Malformed"/>.</returns>
    private static ChunkStep Scan(
        ref ChunkedBody chunked, in ReadOnlySequence<byte> input, out SequencePosition consumed)
    {
        var reader = new SequenceReader<byte>(input);
        ChunkStep step;
        do
        {
            step = chunked.Read(ref reader, long.MaxValue, out _);
        }
        while (step == ChunkStep.Data);
        consumed = reader.Position;
        return step;
    }

    private static async Task SendAsync(Socket socket, ReadOnlyMemory<byte> data, IdleWatch watch)
    {
        await Tunnel.SendAllAsync(socket, data, watch.Token);
        watch.Touch();
    }

    private static async Task SendAsync(Socket socket, ReadOnlySequence<byte> data, IdleWatch watch)
    {
        foreach (var segment in data)
            await Tunnel.SendAllAsync(socket, segment, watch.Token);
        watch.Touch();
    }

    /// <summary>How the request's side ended.</summary>
    private enum RequestEnd
    {
        /// <summary>The body was sent whole, and the client then closed or was stopped waiting for.</summary>
        Complete,

        /// <summary>The client stopped sending before the body was whole.</summary>
        ClientClosed,

        /// <summary>The chunked body wasn't well formed.</summary>
        Malformed,

        /// <summary>Cancelled, or the client's connection failed.</summary>
        Cancelled,
    }

    /// <summary>How the response's side ended.</summary>
    private enum ResponseEnd
    {
        /// <summary>The response was relayed whole.</summary>
        Complete,

        /// <summary>The destination closed or failed, or sent something that can't be forwarded.</summary>
        Failed,

        /// <summary>Idle for too long, or the request's side failed.</summary>
        Aborted,
    }
}
