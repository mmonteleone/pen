namespace Pen.Masking;

/// <summary>Why the session's end can't tell which protected paths lost their protection.</summary>
internal enum ProtectRecordDoubt
{
    /// <summary>pen-proxy left no record.</summary>
    Missing,

    /// <summary>Its record can't be read.</summary>
    Unreadable,

    /// <summary>Its record isn't one pen-proxy writes, or was truncated.</summary>
    Damaged,

    /// <summary>pen-proxy found a loss it couldn't write into its record.</summary>
    Incomplete,

    /// <summary>No run of pen-proxy looked at the paths: the session's first was stopped before its first look.
    /// </summary>
    NeverLooked,

    /// <summary>The record is older than the proxy's last start, so its last run, stopped before its first look,
    /// didn't write it.</summary>
    Stale,

    /// <summary>When the proxy last started isn't known, so whether its last run wrote the record can't be told.
    /// </summary>
    StartUnknown,
}
