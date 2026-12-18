namespace Pen.Masking;

/// <summary>What became of a protected path during the session, as its end finds it.</summary>
internal enum ProtectedPathChange
{
    /// <summary>A file that was missing at the start, and something is there now, of any type.</summary>
    Created,

    /// <summary>Something else is at its path now: another type, or another file or directory (device, inode, and
    /// birth time but on macOS). Its mount went with what it was on, so the agent could reach what's there.</summary>
    Replaced,

    /// <summary>Nothing is at its path now. Its mount went with what it was on.</summary>
    Gone,

    /// <summary>A file that's the one it was, holding something else: written through another name for it, which its
    /// mount doesn't cover, or in place on the host.</summary>
    Changed,

    /// <summary>It couldn't be looked at.</summary>
    NotChecked,
}
