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
}
