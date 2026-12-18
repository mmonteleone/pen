namespace Pen.Egress;

/// <summary>How reading a session's record of its protected paths went (<see cref="ProtectRecordReading"/>).
/// </summary>
internal enum ProtectRecordOutcome
{
    /// <summary>It was read: its losses are the session's.</summary>
    Read,

    /// <summary>There's none: the session protected nothing, or its proxy never got as far as writing one.</summary>
    Missing,

    /// <summary>Something is there that can't be read: a symlink, something other than a regular file, or a file it
    /// may not read.</summary>
    Unreadable,

    /// <summary>It was read but isn't a record pen-proxy writes.</summary>
    Damaged,
}
