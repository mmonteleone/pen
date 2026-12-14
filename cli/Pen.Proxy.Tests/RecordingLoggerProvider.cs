using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Pen.Proxy.Tests;

/// <summary>Records each message logged under one category, in the order they came.</summary>
/// <param name="category">The category to record, such as a type's full name.</param>
internal sealed class RecordingLoggerProvider(string category) : ILoggerProvider
{
    private readonly Lock _gate = new();
    private readonly List<string> _messages = [];

    /// <summary>Gets a copy of the messages recorded so far.</summary>
    public IReadOnlyList<string> Messages
    {
        get
        {
            lock (_gate)
                return [.. _messages];
        }
    }

    public ILogger CreateLogger(string categoryName) =>
        categoryName == category ? new Recorder(this) : NullLogger.Instance;

    public void Dispose()
    {
    }

    private sealed class Recorder(RecordingLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (owner._gate)
                owner._messages.Add(formatter(state, exception));
        }
    }
}
