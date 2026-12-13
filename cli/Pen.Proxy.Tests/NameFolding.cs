using System.Runtime.InteropServices;

namespace Pen.Proxy.Tests;

/// <summary>
/// Makes other spellings answer to an entry on a file system that tells names apart, as they do on one that folds
/// names: an alias is a hard link that listings passed through <see cref="Unlisted"/> leave out, so a lookup on disk
/// finds the entry by a spelling its directory doesn't list. Where the file system folds names itself, the alias
/// already answers and nothing is made.
/// </summary>
internal sealed class NameFolding
{
    private readonly Lock _lock = new();
    private readonly HashSet<string> _aliases = new(StringComparer.Ordinal);

    /// <summary>Makes another spelling, in the same directory, answer to an entry.</summary>
    /// <param name="path">The entry's path, spelled as it's listed.</param>
    /// <param name="alias">The other spelling of its name.</param>
    public void Alias(string path, string alias)
    {
        var aliasPath = Path.Join(Path.GetDirectoryName(path), alias);
        if (Path.Exists(aliasPath))
            return;
        if (Link(path, aliasPath) != 0)
            throw new IOException($"link {aliasPath} to {path} failed: errno {Marshal.GetLastPInvokeError()}");
        lock (_lock)
            _aliases.Add(aliasPath);
    }

    /// <summary>Leaves the aliases out of a directory's listed names.</summary>
    public string[] Unlisted(string directory, string[] names)
    {
        lock (_lock)
            return [.. names.Where(name => !_aliases.Contains(Path.Join(directory, name)))];
    }

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string existing, string alias);
}
