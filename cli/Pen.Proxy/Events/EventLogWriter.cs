using System.Buffers;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Health;
using Pen.Proxy.Hosting;
using Pen.Shared.Control;

namespace Pen.Proxy.Events;

/// <summary>Writes every published event to the event log's files, as one JSON line each.</summary>
/// <remarks>
/// <para>It subscribes when it's created, before any service starts, so it sees every event. Events are written in
/// batches as they arrive, each batch with one write, so a reader sees only whole lines. When its buffer dropped
/// events, or a write failed and lost some, a <see cref="ControlReply.Dropped"/> line counting them comes before the
/// next event.</para>
/// <para>Before a line would take the current file past <see cref="EventOptions.MaxFileBytes"/>, the file is rotated
/// (<see cref="EventLogFile.RotateAsync"/>), so the log keeps at most two files. On stop, the events published by
/// then are written before it ends.</para>
/// <para>A failed write doesn't stop the proxy: it's logged once until a write succeeds again, and its events are
/// counted as dropped. While rotating fails, the events that would go past the limit are lost, so the file stays
/// bounded.</para>
/// </remarks>
internal sealed partial class EventLogWriter : ProxyService
{
    /// <summary>How long the writer's final write may take once it's asked to stop.</summary>
    /// <remarks>The writer stops last, after every feature, and a feature that drains for the whole of the host's
    /// <see cref="ProxyOptions.ShutdownTimeout"/> leaves it none of that. So its stop has a deadline of its own, and
    /// the container's stop grace period covers both.</remarks>
    internal static readonly TimeSpan FinalWriteTimeout = TimeSpan.FromSeconds(2);

    /// <summary>The most lines held before they're written.</summary>
    private const int MaxBatchLines = 256;

    private readonly EventSubscription _subscription;
    private readonly EventLogFile _file;
    private readonly long _maxFileBytes;
    private readonly ProxyMetrics _metrics;
    private readonly ILogger<EventLogWriter> _logger;
    private readonly TimeProvider _time;
    private readonly ArrayBufferWriter<byte> _line = new();
    private readonly ArrayBufferWriter<byte> _pending = new();
    private readonly Utf8JsonWriter _json;

    // Events lost to failed writes, which the next dropped notice counts with the buffer's drops.
    private long _lost;

    // The drops the file already reports, those the pending lines will once written, and those noted so far, the
    // line being added included.
    private long _reported;
    private long _pendingNoted;
    private long _noted;

    private int _pendingLines;
    private int _pendingEvents;

    // 1 while an event has been read and isn't among the pending lines yet.
    private int _inHand;
    private bool _failing;

    public EventLogWriter(
        IOptions<ProxyOptions> options,
        EventPublisher publisher,
        ProxyMetrics metrics,
        Readiness readiness,
        TimeProvider time,
        ILogger<EventLogWriter> logger)
        : base(EventLog.ComponentName, readiness)
    {
        var settings = options.Value.Events;
        var directory = settings.Directory
            ?? throw new InvalidOperationException("the event log runs only with Events:Directory set");
        _file = new EventLogFile(directory);
        _maxFileBytes = settings.MaxFileBytes;
        _metrics = metrics;
        _logger = logger;
        _time = time;
        _json = new Utf8JsonWriter(_line);
        _subscription = publisher.Subscribe();
    }

    public override void Dispose()
    {
        _subscription.Dispose();
        _file.Dispose();
        _json.Dispose();
        base.Dispose();
    }

    /// <summary>Stops the writer once it has written what was published by now, or after
    /// <see cref="FinalWriteTimeout"/>, whatever is left of the host's deadline.</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        using var deadline = new CancellationTokenSource(FinalWriteTimeout, _time);
        await base.StopAsync(deadline.Token);
    }

    protected override async Task ServeAsync(CancellationToken stoppingToken)
    {
        await _file.OpenAsync();
        Readiness.Report(Component, HealthState.Ready, null);
        try
        {
            while (await _subscription.Reader.WaitToReadAsync(stoppingToken))
                await WriteAvailableAsync();
        }
        finally
        {
            // Whatever was published before the stop is written; nothing more is offered.
            _subscription.Dispose();
            await WriteAvailableAsync();
        }
    }

    /// <summary>Writes every event buffered now, with any dropped notice due before each.</summary>
    private async Task WriteAvailableAsync()
    {
        var reader = _subscription.Reader;
        try
        {
            while (true)
            {
                // Read before the event: whatever was dropped by then was older than it.
                var dropped = _subscription.Dropped + _lost;
                if (!reader.TryRead(out var domainEvent))
                    break;
                _inHand = 1;
                if (dropped != _noted)
                {
                    EventLines.WriteReply(_json, Reset(), new ControlReply.Dropped(dropped - _noted));
                    _noted = dropped;
                    await AddLineAsync();
                }
                EventLines.WriteEvent(_json, Reset(), domainEvent);
                await AddLineAsync(isEvent: true);
            }
            await FlushAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The pending lines are lost: their events are counted, and their notice is due again.
            var lost = _pendingEvents + _inHand;
            _lost += lost;
            _metrics.EventLogLost.Add(lost);
            _inHand = 0;
            _noted = _reported;
            _pendingNoted = _reported;
            ClearPending();
            if (!_failing)
                LogWriteFailed(_logger, ex);
            _failing = true;
        }
    }

    private ArrayBufferWriter<byte> Reset()
    {
        _line.ResetWrittenCount();
        return _line;
    }

    /// <summary>Adds the line in <see cref="_line"/> to the pending lines, writing them first and rotating if it
    /// would take the current file past its limit, and writing them after it if the batch is full.</summary>
    /// <param name="isEvent">Whether the line is an event, rather than a dropped notice.</param>
    private async Task AddLineAsync(bool isEvent = false)
    {
        // Open again after a failed rotation, so the length checked is the file's.
        await _file.OpenAsync();
        var written = _file.Length + _pending.WrittenCount;
        if (written > 0 && written + _line.WrittenCount > _maxFileBytes)
        {
            await FlushAsync();
            await _file.RotateAsync();
        }
        _pending.Write(_line.WrittenSpan);
        _pendingNoted = _noted;
        if (isEvent)
        {
            _pendingEvents++;
            _inHand = 0;
        }
        if (++_pendingLines >= MaxBatchLines)
            await FlushAsync();
    }

    /// <summary>Writes the pending lines to the current file.</summary>
    private async Task FlushAsync()
    {
        if (_pending.WrittenCount == 0)
            return;
        await _file.AppendAsync(_pending.WrittenMemory);
        _reported = _pendingNoted;
        ClearPending();
        if (_failing)
            LogWriting(_logger);
        _failing = false;
    }

    private void ClearPending()
    {
        _pending.ResetWrittenCount();
        _pendingLines = 0;
        _pendingEvents = 0;
    }

    [LoggerMessage(EventId = 50, Level = LogLevel.Warning,
        Message = "couldn't write to the event log; its events are counted as dropped until a write succeeds")]
    private static partial void LogWriteFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 51, Level = LogLevel.Information, Message = "writing to the event log again")]
    private static partial void LogWriting(ILogger logger);
}
