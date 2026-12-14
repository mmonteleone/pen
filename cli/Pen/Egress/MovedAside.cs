namespace Pen.Egress;

/// <summary>
/// A .git, or the HEAD of a directory laid out as a git dir, that the proxy's watcher moved aside while a session ran,
/// or found and couldn't move, as its event log records it.
/// </summary>
/// <param name="Tree">The project dir the watcher watched, at the path the host has it.</param>
/// <param name="Path">
/// Where it was, relative to <paramref name="Tree"/>, with '/' between names; between double quotes, as Git quotes a
/// path, when it isn't UTF-8 or starts with a double quote. The agent chose its names, so whoever prints it escapes it.
/// </param>
/// <param name="MovedTo">Where it is now, in the same form and directory; null when it couldn't be moved.</param>
/// <param name="Reason">Why it couldn't be moved; null when it was.</param>
/// <param name="DirectoryMoved">Whether the directory it was in couldn't be found at its path as the watcher moved it
/// (moved, removed or shut), so <paramref name="Path"/> and <paramref name="MovedTo"/> are where it was found and may
/// lead nowhere now.</param>
internal sealed record MovedAside(
    string Tree, string Path, string? MovedTo, string? Reason, bool DirectoryMoved = false)
{
    /// <summary>Gets whether <see cref="Path"/> or <see cref="MovedTo"/> is Git-quoted, so no command can name it.
    /// </summary>
    public bool IsQuoted => Path.StartsWith('"') || (MovedTo?.StartsWith('"') ?? false);

    /// <summary>
    /// Gets whether what was moved is a HEAD, whose directory was laid out as a git dir, rather than a .git.
    /// </summary>
    public bool IsGitDirLayout => Path is "HEAD" or "\"HEAD\""
        || Path.EndsWith("/HEAD", StringComparison.Ordinal)
        || Path.EndsWith("/HEAD\"", StringComparison.Ordinal);
}
