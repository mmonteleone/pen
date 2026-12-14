using System.ComponentModel.DataAnnotations;
using Pen.Shared.Control;

namespace Pen.Proxy.Configuration;

/// <summary>Limits for the in-process event publisher, and where the event log writes.</summary>
internal sealed class EventOptions
{
    /// <summary>Gets or sets how many events each subscriber's buffer holds before it drops the oldest.</summary>
    [Range(1, 1_000_000)]
    public int SubscriberCapacity { get; set; } = 4096;

    /// <summary>Gets or sets the directory the event log writes its files to, an absolute path, which
    /// <c>ProxyOptionsLoader</c> checks; null, the default, leaves the event log off.</summary>
    /// <remarks>pen binds the session's <c>events/</c> directory here.</remarks>
    public string? Directory { get; set; }

    /// <summary>Gets or sets how large the event log's current file may grow before it's replaced by a new one, in
    /// bytes; a line longer than this gets a file to itself.</summary>
    [Range(1024, 1024 * 1024 * 1024)]
    public int MaxFileBytes { get; set; } = EventLogFiles.DefaultMaxFileBytes;
}
