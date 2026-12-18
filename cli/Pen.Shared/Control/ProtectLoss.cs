using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>How a path the session protects lost its protection (<see cref="ProtectLost"/>,
/// <see cref="ProtectRecord"/>), by what pen-proxy found at the path once its mount was gone.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProtectLoss>))]
internal enum ProtectLoss
{
    /// <summary>Something pen-mount protects is there: what was protected was replaced, or renamed and something put
    /// in its place, or the mount there was left writable.</summary>
    [JsonStringEnumMemberName("replaced")]
    Replaced,

    /// <summary>Nothing is there: what was protected was removed or renamed away.</summary>
    [JsonStringEnumMemberName("removed")]
    Removed,

    /// <summary>Something pen-mount won't protect is there (a symlink there or on the way, or something other than a
    /// regular file or directory, or a file where a directory was bound over itself), so it stays unprotected while it
    /// is.</summary>
    [JsonStringEnumMemberName("unprotectable")]
    Unprotectable,

    /// <summary>A mount protects it, but pen-proxy, after a restart, couldn't confirm it's the mount that protected it
    /// before (the kernel gives no mount ID that's never reused, Linux 6.8's, or it couldn't be read), so it may have
    /// been lost and protected again meanwhile. The only reason a later, plainer one replaces.</summary>
    [JsonStringEnumMemberName("unverified")]
    Unverified,
}
