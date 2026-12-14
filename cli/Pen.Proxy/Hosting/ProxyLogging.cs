using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;

namespace Pen.Proxy.Hosting;

/// <summary>pen-proxy's logging: one JSON object per line on the console, for <c>docker logs</c>.</summary>
internal static class ProxyLogging
{
    private const int MaxQueuedLines = 10_000;

    /// <summary>Replaces <paramref name="logging"/>'s providers with the JSON console.</summary>
    /// <param name="logging">The host's, or a standalone factory's, logging builder.</param>
    public static void Configure(ILoggingBuilder logging)
    {
        logging.ClearProviders();
        logging.SetMinimumLevel(LogLevel.Information);
        // The framework's own information messages (hosting environment, content root) are noise in a container.
        logging.AddFilter("Microsoft", LogLevel.Warning);
        logging.AddJsonConsole(console =>
        {
            console.UseUtcTimestamp = true;
            console.TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
            // Read by people and log tools, never embedded in HTML: escape only what JSON requires, so paths and
            // messages stay legible.
            console.JsonWriterOptions = new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        });
        // A stalled stdout (a paused log reader) must never block the code that logs: past this backlog, new lines
        // are dropped and the logger reports how many.
        logging.Services.Configure<ConsoleLoggerOptions>(console =>
        {
            console.QueueFullMode = ConsoleLoggerQueueFullMode.DropWrite;
            console.MaxQueueLength = MaxQueuedLines;
        });
    }
}
