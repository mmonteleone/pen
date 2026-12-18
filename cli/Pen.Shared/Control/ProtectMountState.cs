using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>Whether a mount protected a path at pen-proxy's last look (<see cref="ProtectRecordEntry"/>).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProtectMountState>))]
internal enum ProtectMountState
{
    /// <summary>No run of pen-proxy has looked yet: the session's first run wrote the record as it started.</summary>
    [JsonStringEnumMemberName("unknown")]
    Unknown,

    /// <summary>No mount protected it: start.sh found nothing there or something pen-mount refuses, or the mount
    /// was lost.</summary>
    [JsonStringEnumMemberName("unprotected")]
    Unprotected,

    /// <summary>Its mount was on top at it.</summary>
    [JsonStringEnumMemberName("protected")]
    Protected,
}
