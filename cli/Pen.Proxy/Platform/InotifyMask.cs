namespace Pen.Proxy.Platform;

/// <summary>inotify's event and watch flags (<c>&lt;sys/inotify.h&gt;</c>), the same on every Linux architecture.
/// </summary>
[Flags]
internal enum InotifyMask : uint
{
    None = 0,

    /// <summary>A file in the directory was written to (IN_MODIFY).</summary>
    Modify = 0x2,

    /// <summary>An entry was moved into the directory (IN_MOVED_TO).</summary>
    MovedTo = 0x80,

    /// <summary>An entry was made in the directory (IN_CREATE).</summary>
    Create = 0x100,

    /// <summary>The queue overflowed and events were dropped (IN_Q_OVERFLOW), with no watch.</summary>
    QueueOverflow = 0x4000,

    /// <summary>The watch is gone: removed, or its directory deleted or unmounted (IN_IGNORED).</summary>
    Ignored = 0x8000,

    /// <summary>Watch only a directory (IN_ONLYDIR).</summary>
    OnlyDirectory = 0x01000000,

    /// <summary>Don't follow a symlink at the path's last name (IN_DONT_FOLLOW).</summary>
    DontFollow = 0x02000000,

    /// <summary>Report nothing for an entry once it's unlinked from the directory (IN_EXCL_UNLINK).</summary>
    ExcludeUnlinked = 0x04000000,

    /// <summary>The entry an event names is a directory (IN_ISDIR).</summary>
    IsDirectory = 0x40000000,
}
