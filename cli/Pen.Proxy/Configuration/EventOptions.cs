using System.ComponentModel.DataAnnotations;

namespace Pen.Proxy.Configuration;

/// <summary>Limits for the in-process event publisher.</summary>
internal sealed class EventOptions
{
    /// <summary>Gets or sets how many events each subscriber's buffer holds before it drops the oldest.</summary>
    [Range(1, 1_000_000)]
    public int SubscriberCapacity { get; set; } = 4096;
}
