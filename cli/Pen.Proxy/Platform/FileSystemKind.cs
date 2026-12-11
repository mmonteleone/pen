namespace Pen.Proxy.Platform;

/// <summary>Where the files under a path live, as its file system's type tells.</summary>
internal enum FileSystemKind
{
    /// <summary>A file system type not known here: treated as if it could do anything another can.</summary>
    Unknown,

    /// <summary>
    /// A Linux disk or memory file system on the machine pen-proxy runs on: names differ unless the casefold flag
    /// says otherwise, and the kernel serving pen-proxy stamps the times.
    /// </summary>
    Local,

    /// <summary>
    /// Files a VM's file sharing serves from its host, the machine the user works on. The host decides whether names
    /// fold and stamps the times with its own clock.
    /// </summary>
    VmShared,

    /// <summary>
    /// An overlay of Linux file systems, as a container's own files are: <see cref="Local"/> in all but birth times.
    /// Copying a lower layer's file up, as the first change to it does, keeps its inode and gives it a new birth time.
    /// </summary>
    Overlay,
}
