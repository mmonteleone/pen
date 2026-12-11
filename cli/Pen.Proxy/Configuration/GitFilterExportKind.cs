namespace Pen.Proxy.Configuration;

/// <summary>Which rules an export is served with.</summary>
internal enum GitFilterExportKind
{
    /// <summary>A repository's git dir, with the git dir rules (<c>Policy.ForGitDir</c>).</summary>
    GitDir,

    /// <summary>A submodule's working tree, where nothing may be named <c>.git</c> (<c>Policy.ForWorkingTree</c>).
    /// </summary>
    WorkingTree,
}
