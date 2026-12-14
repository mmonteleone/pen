namespace Pen.Proxy.Configuration;

/// <summary>A directory the git filter serves over FUSE, mounted over the same path in the target's mount namespace.
/// </summary>
/// <remarks><c>ProxyOptionsLoader</c> checks <see cref="Root"/> and <see cref="Kind"/>.</remarks>
internal sealed class GitFilterExport
{
    /// <summary>Gets or sets the export's root: an absolute path in normal form, not <c>/</c>, with no control
    /// character. Pen binds each export at the same path in the proxy's container as in the target's, so it's both
    /// the directory pen-proxy serves and the mount point start.sh mounts the filter over.</summary>
    public string? Root { get; set; }

    /// <summary>Gets or sets which rules the export is served with.</summary>
    public GitFilterExportKind Kind { get; set; } = GitFilterExportKind.GitDir;

    /// <summary>Gets or sets whether the export is pinned: a nested clone's <c>.git</c>, served only while it's the
    /// directory pen-mount first mounted the filter over (by device and inode), and never mounted again over another.
    /// The watcher keeps it, as a <c>Watcher:Kept</c> entry, only while it's that directory.</summary>
    /// <remarks>Only a <see cref="GitFilterExportKind.GitDir"/> export may be pinned.</remarks>
    public bool Pinned { get; set; }

    /// <summary>Gets or sets the names of the entries in a <see cref="GitFilterExportKind.GitDir"/> export's
    /// <c>worktrees/</c> that may change, by the entry rules: those of the session's own linked worktrees. Every other
    /// entry is read-only.</summary>
    /// <remarks>Each is one name, not "." or "..", with no control character.</remarks>
    public IReadOnlyList<string> Worktrees { get; set; } = [];

    /// <summary>Gets or sets whether the main worktree's own state in a <see cref="GitFilterExportKind.GitDir"/>
    /// export's root may change: false where the export is a linked worktree's common dir, served to a session that
    /// doesn't have the main worktree.</summary>
    public bool MainWorktree { get; set; } = true;

    /// <summary>Gets or sets whether the filter is mounted read-only over the export, so the kernel refuses every
    /// change there (EROFS) before the filter sees it: a linked worktree's common dir outside the project, which a
    /// docker session's proxy-dind serves to the containers in dind read-only, from a read-only bind.</summary>
    public bool ReadOnly { get; set; }
}
