using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Pen.Proxy.Events;
using Pen.Shared.Control;

namespace Pen.Proxy.Control;

/// <summary>One client's conversation with the control channel, from its hello until either side closes.</summary>
/// <remarks>
/// <para>Requests are answered one at a time, in order. Once subscribed, events are written between replies; a
/// lock keeps each message whole. Once the client closes its side, every request it sent has been answered, so the
/// connection closes.</para>
/// <para>Whatever the client sends or does ends at most this connection: a line that isn't a request gets an error
/// and the next line is read, and a line too long to frame, a failed hello or an unexpected failure closes it.</para>
/// </remarks>
internal sealed partial class ControlConnection : IDisposable
{
    /// <summary>The most events written together before the stream is flushed to the socket.</summary>
    private const int MaxEventBatch = 64;

    private static readonly JsonReaderOptions ReaderOptions = new()
    {
        MaxDepth = ControlJson.Default.Options.MaxDepth,
    };

    private readonly NetworkStream _stream;
    private readonly ControlHandler _handler;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;

    // The buffer each message is written into, and its writer, reused for every message under _writing.
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly ArrayBufferWriter<byte> _buffer = new();
    private readonly Utf8JsonWriter _json;

    private bool _greeted;
    private EventSubscription? _subscription;
    private Task? _pump;

    private ControlConnection(Socket socket, ControlHandler handler, TimeProvider time, ILogger logger)
    {
        _stream = new NetworkStream(socket, ownsSocket: true);
        _handler = handler;
        _time = time;
        _logger = logger;
        _json = new Utf8JsonWriter(_buffer);
    }

    /// <summary>Serves an accepted connection until it closes or the server stops, then closes it.</summary>
    /// <param name="socket">The connection, which this disposes.</param>
    /// <param name="handler">What answers its requests.</param>
    /// <param name="time">The clock the hello's deadline runs on.</param>
    /// <param name="logger">Where its failures are logged.</param>
    /// <param name="stoppingToken">Cancelled when the server stops.</param>
    /// <returns>A task that never fails.</returns>
    public static async Task RunAsync(
        Socket socket, ControlHandler handler, TimeProvider time, ILogger logger, CancellationToken stoppingToken)
    {
        using var connection = new ControlConnection(socket, handler, time, logger);
        await connection.RunAsync(stoppingToken);
    }

    /// <summary>Closes the connection.</summary>
    public void Dispose()
    {
        _subscription?.Dispose();
        _stream.Dispose();
        _json.Dispose();
        _writing.Dispose();
    }

    private async Task RunAsync(CancellationToken stoppingToken)
    {
        using var closing = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        try
        {
            await ServeAsync(closing.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException
            or ObjectDisposedException)
        {
            // The client went away, its hello was late, or the server is stopping.
        }
        catch (Exception ex)
        {
            LogConnectionFailed(_logger, ex);
        }
        finally
        {
            await closing.CancelAsync();
            if (_pump is not null)
                await _pump;
        }
    }

    /// <summary>Reads and answers lines until the client closes its side or a line ends the conversation.</summary>
    private async Task ServeAsync(CancellationToken token)
    {
        var input = PipeReader.Create(_stream, new StreamPipeReaderOptions(leaveOpen: true));
        // Until the hello arrives, reads also end at its deadline.
        using var hello = new CancellationTokenSource(_handler.HandshakeTimeout, _time);
        using var beforeHello = CancellationTokenSource.CreateLinkedTokenSource(token, hello.Token);
        try
        {
            while (true)
            {
                var result = await input.ReadAsync(_greeted ? token : beforeHello.Token);
                var buffer = result.Buffer;
                try
                {
                    while (TryTakeLine(ref buffer, out var line))
                    {
                        if (!await AnswerLineAsync(line, token))
                            return;
                    }
                    if (buffer.Length > ControlProtocol.MaxLineBytes)
                    {
                        await RefuseLongLineAsync(token);
                        return;
                    }
                    if (result.IsCompleted)
                    {
                        // The client closed its side: a last line without its newline is still a line.
                        if (!buffer.IsEmpty)
                            await AnswerLineAsync(buffer, token);
                        return;
                    }
                }
                finally
                {
                    input.AdvanceTo(buffer.Start, buffer.End);
                }
            }
        }
        finally
        {
            await input.CompleteAsync();
        }
    }

    /// <summary>Takes the next complete line off the front of <paramref name="buffer"/>.</summary>
    /// <returns>Whether there was one; <paramref name="line"/> has no newline.</returns>
    private static bool TryTakeLine(ref ReadOnlySequence<byte> buffer, out ReadOnlySequence<byte> line)
    {
        var reader = new SequenceReader<byte>(buffer);
        if (!reader.TryReadTo(out line, (byte)'\n'))
            return false;
        buffer = buffer.Slice(reader.Position);
        return true;
    }

    /// <summary>Answers one line.</summary>
    /// <returns>Whether the conversation goes on.</returns>
    private async Task<bool> AnswerLineAsync(ReadOnlySequence<byte> line, CancellationToken token)
    {
        if (line.Length > ControlProtocol.MaxLineBytes)
        {
            await RefuseLongLineAsync(token);
            return false;
        }
        var request = Parse(line);
        if (!_greeted)
            return await GreetAsync(request, token);
        var reply = request switch
        {
            null => new ControlReply.Error(ControlErrors.Malformed, "the line isn't a control request in JSON"),
            ControlRequest.Hello => new ControlReply.Error(ControlErrors.HandshakeRequired, "hello was already said"),
            ControlRequest.SetPolicy setPolicy => _handler.SetPolicy(setPolicy),
            ControlRequest.Status => _handler.ReportStatus(),
            ControlRequest.Subscribe => Subscribe(),
            _ => new ControlReply.Error(ControlErrors.Malformed, "the line isn't a control request in JSON"),
        };
        await SendAsync(reply, token);
        // Started only once the reply is out, so it comes before the first event.
        if (reply is ControlReply.Subscribed && _subscription is { } subscription)
            _pump = PumpEventsAsync(subscription, token);
        return true;
    }

    /// <summary>Parses one line as a request.</summary>
    /// <returns>The request, or null when the line isn't one.</returns>
    private static ControlRequest? Parse(ReadOnlySequence<byte> line)
    {
        try
        {
            var reader = new Utf8JsonReader(line, ReaderOptions);
            var request = JsonSerializer.Deserialize(ref reader, ControlJson.Default.ControlRequest);
            // Anything but white space after the object fails here.
            return reader.Read() ? null : request;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Answers the first line, which must be a hello in this server's version.</summary>
    /// <returns>Whether the conversation goes on.</returns>
    private async Task<bool> GreetAsync(ControlRequest? request, CancellationToken token)
    {
        if (request is not ControlRequest.Hello hello)
        {
            LogNoHello(_logger);
            await SendAsync(
                new ControlReply.Error(ControlErrors.HandshakeRequired, "the first line must be a hello"), token);
            return false;
        }
        await SendAsync(new ControlReply.Hello(ControlProtocol.Version), token);
        if (hello.Version != ControlProtocol.Version)
        {
            LogUnsupportedVersion(_logger, hello.Version);
            await SendAsync(
                new ControlReply.Error(
                    ControlErrors.UnsupportedVersion,
                    $"pen-proxy speaks control protocol {ControlProtocol.Version}, not {hello.Version}"),
                token);
            return false;
        }
        _greeted = true;
        return true;
    }

    private async Task RefuseLongLineAsync(CancellationToken token)
    {
        LogLineTooLong(_logger, ControlProtocol.MaxLineBytes);
        await SendAsync(
            new ControlReply.Error(
                ControlErrors.TooLong, $"a line is longer than {ControlProtocol.MaxLineBytes} bytes"),
            token);
    }

    /// <summary>Subscribes the connection to events, once.</summary>
    /// <returns>The reply.</returns>
    private ControlReply Subscribe()
    {
        if (_subscription is not null)
            return new ControlReply.Error(ControlErrors.AlreadySubscribed, "this connection already subscribed");
        _subscription = _handler.Subscribe();
        return new ControlReply.Subscribed();
    }

    /// <summary>Writes one reply.</summary>
    private async Task SendAsync(ControlReply reply, CancellationToken token)
    {
        await _writing.WaitAsync(token);
        try
        {
            _buffer.ResetWrittenCount();
            WriteLine(reply);
            await _stream.WriteAsync(_buffer.WrittenMemory, token);
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <summary>Appends <paramref name="reply"/> and its newline to the buffer.</summary>
    private void WriteLine(ControlReply reply)
    {
        _json.Reset(_buffer);
        JsonSerializer.Serialize(_json, reply, ControlJson.Default.ControlReply);
        _json.Flush();
        _buffer.Write("\n"u8);
    }

    /// <summary>Writes each event as it's published, in batches, with a count of any lost before it, until the
    /// connection closes.</summary>
    /// <returns>A task that never fails.</returns>
    private async Task PumpEventsAsync(EventSubscription subscription, CancellationToken token)
    {
        try
        {
            var reader = subscription.Reader;
            var reported = 0L;
            while (await reader.WaitToReadAsync(token))
            {
                await _writing.WaitAsync(token);
                try
                {
                    _buffer.ResetWrittenCount();
                    for (var count = 0; count < MaxEventBatch; count++)
                    {
                        // Read before the event: whatever was dropped by then was older than it.
                        var dropped = subscription.Dropped;
                        if (!reader.TryRead(out var domainEvent))
                            break;
                        if (dropped != reported)
                        {
                            WriteLine(new ControlReply.Dropped(dropped - reported));
                            reported = dropped;
                        }
                        WriteEvent(domainEvent);
                    }
                    await _stream.WriteAsync(_buffer.WrittenMemory, token);
                }
                finally
                {
                    _writing.Release();
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException
            or ObjectDisposedException)
        {
            // The connection is closing.
        }
        catch (Exception ex)
        {
            LogConnectionFailed(_logger, ex);
        }
    }

    /// <summary>Appends <paramref name="domainEvent"/> as a <see cref="ControlReply.Event"/> line, without
    /// allocating a reply for it.</summary>
    private void WriteEvent(ProxyEvent domainEvent)
    {
        _json.Reset(_buffer);
        _json.WriteStartObject();
        _json.WriteString(ControlJson.TypeProperty, "event");
        _json.WritePropertyName("event");
        JsonSerializer.Serialize(_json, domainEvent, ControlJson.Default.ProxyEvent);
        _json.WriteEndObject();
        _json.Flush();
        _buffer.Write("\n"u8);
    }

    [LoggerMessage(EventId = 31, Level = LogLevel.Warning, Message = "a control connection failed")]
    private static partial void LogConnectionFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 32, Level = LogLevel.Warning,
        Message = "closed a control connection that didn't start with a hello")]
    private static partial void LogNoHello(ILogger logger);

    [LoggerMessage(EventId = 33, Level = LogLevel.Warning,
        Message = "closed a control connection that speaks protocol {Version}")]
    private static partial void LogUnsupportedVersion(ILogger logger, int version);

    [LoggerMessage(EventId = 34, Level = LogLevel.Warning,
        Message = "closed a control connection that sent a line over {Limit} bytes")]
    private static partial void LogLineTooLong(ILogger logger, int limit);
}
