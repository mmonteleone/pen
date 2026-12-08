namespace Pen.Proxy.GitFilter;

/// <summary>Keeps no versions: a replaced version's ID is forgotten at once, and the file is served from its path.
/// </summary>
internal sealed class DiscardedVersions : IFileVersions
{
    /// <inheritdoc/>
    /// <returns>False: the replaced version isn't served.</returns>
    public bool Add(FileVersion version) => false;
}
