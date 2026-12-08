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
}
