namespace Pen.Proxy.Platform;

/// <summary>How adding an inotify watch ended.</summary>
internal enum AddWatchOutcome
{
    /// <summary>The directory is watched.</summary>
    Added,

    /// <summary>Permission to read the directory was denied (EACCES, EPERM).</summary>
    Denied,

    /// <summary>Nothing is there, or not a directory (ENOENT, ENOTDIR).</summary>
    Gone,

    /// <summary>The user's limit on watches, or the kernel's memory, is reached (ENOSPC, ENOMEM).</summary>
    NoRoom,

    /// <summary>It failed for another reason.</summary>
    Failed,
}
