namespace Pen.Proxy.Watching;

/// <summary>What a <see cref="TreeNotice"/> asks of the watcher.</summary>
internal enum TreeNoticeKind
{
    /// <summary>A new entry with no <c>.git</c> on its path: if it's a directory, scan it.</summary>
    Entry,

    /// <summary>A <c>.git</c> that's new or whose content changed: move it aside unless it's kept.</summary>
    DotGit,
}
