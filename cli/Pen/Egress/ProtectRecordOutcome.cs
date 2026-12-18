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

    /// <summary>pen-proxy found a loss it couldn't write into it
    /// (<see cref="Shared.Control.ProtectRecord.IncompleteMarkerName"/>), so it may lack one; what it lists, where it
    /// could be read, is lost all the same.</summary>
    Incomplete,
}
