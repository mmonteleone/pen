namespace Pen.Proxy.Configuration;

/// <summary>How a path is protected.</summary>
internal enum ProtectedPathKind
{
    /// <summary>A directory bound over itself, read-write and recursively, so the target can't rename it away and put
    /// something else at a protected path below it, and the mounts inside it stay.</summary>
    SelfBind,

    /// <summary>A file or directory bound over itself read-only (recursively, so a directory's mounts inside it stay).
    /// </summary>
    ReadOnly,
}
