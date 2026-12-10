using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Unicode;
using Pen.Shared.Git;
using Pen.Shared.Text;

namespace Pen.Proxy.Watching;

/// <summary>Decides, from paths and a <c>.git</c> file's content alone, which entries in a working tree the watcher
/// moves aside: every <c>.git</c>, in any spelling (<see cref="DotGit"/>), but the repository's git dir, the entries
/// the session started with while each is the directory it started as (which <see cref="TreeScanner"/> checks), the
/// linked worktrees' <c>.git</c> files the session started with while each holds what it held then, and a <c>.git</c>
/// file pointing into the git dir's <c>modules/</c> or <c>worktrees/</c>.</summary>
/// <remarks>Paths relative to the tree are the bytes their names are (<see cref="TreePaths"/>), with '/' between
/// names, no empty name, and no "." or "..".</remarks>
internal sealed class TreeRules
{
    /// <summary>What goes between a moved <c>.git</c>'s name and its random suffix.</summary>
    public const string QuarantineInfix = ".pen-quarantine-";

    /// <summary>The longest name, in bytes, Linux's file systems take.</summary>
    public const int MaxNameBytes = 255;

    /// <summary>The longest <c>.git</c> file read to tell whether it's kept; a longer one is moved.</summary>
    public const int MaxGitFileBytes = 4096;

    /// <summary>The name a moved <c>.git</c> gets when its own, with the suffix, would still be a <c>.git</c>.
    /// </summary>
    private static ReadOnlySpan<byte> PlainQuarantineName => "dotgit"u8;

    private const string GitFilePrefix = "gitdir: ";

    private readonly string _treePrefix;
    private readonly byte[]? _gitDirInTreeBytes;
    private readonly string? _modules;
    private readonly string? _worktrees;
    private readonly FrozenSet<string> _kept;
    private readonly Dictionary<byte[], byte[]> _keptFiles = new(TreePaths.Comparer);

    /// <summary>Creates the rules for one tree.</summary>
    /// <param name="tree">The tree's root, an absolute path.</param>
    /// <param name="gitDir">The repository's git dir, an absolute path, or null when the tree isn't in one.</param>
    /// <param name="kept">The <c>.git</c> entries the session started with, relative to the tree.</param>
    /// <param name="keptFiles">The linked worktrees' <c>.git</c> files the session started with, relative to the tree,
    /// with what each held then.</param>
    public TreeRules(
        string tree,
        string? gitDir,
        IEnumerable<string> kept,
        IEnumerable<KeyValuePair<string, byte[]>>? keptFiles = null)
    {
        foreach (var (path, content) in keptFiles ?? [])
        {
            var slash = path.LastIndexOf('/');
            _keptFiles[TreePaths.FromText(slash < 0 ? "" : path[..slash])] = content;
        }
        Tree = Trim(tree);
        _treePrefix = Tree.EndsWith('/') ? Tree : Tree + "/";
        GitDir = gitDir is null ? null : Trim(gitDir);
        if (GitDir is not null)
        {
            _gitDirInTreeBytes = TryGetRelativePath(GitDir, out var relative) ? TreePaths.FromText(relative) : null;
            _modules = Path.Join(GitDir, "modules") + "/";
            _worktrees = Path.Join(GitDir, "worktrees") + "/";
        }
        _kept = kept.ToFrozenSet(StringComparer.Ordinal);
    }

    /// <summary>Gets the tree's root, without a trailing '/'.</summary>
    public string Tree { get; }

    /// <summary>Gets the repository's git dir, without a trailing '/', or null.</summary>
    public string? GitDir { get; }

    /// <summary>Decides what a change to <paramref name="relative"/> asks of the watcher.</summary>
    /// <param name="relative">The entry, relative to the tree (<see cref="TreePaths"/>).</param>
    /// <param name="contentChanged">Whether it's about a file's content, not a new entry.</param>
    /// <param name="queued">When the change was queued.</param>
    /// <returns>
    /// A <see cref="TreeNoticeKind.DotGit"/> notice for the first <c>.git</c> on the path when it may be moved (a kept
    /// entry itself included, which is kept only while it's the directory it started as); an
    /// <see cref="TreeNoticeKind.Entry"/> notice for a new entry on a path with no <c>.git</c>, which may be a
    /// directory to scan; or null when there's nothing to do: the path is the tree itself, in the git dir or in a kept
    /// entry, or a file's content changed with no <c>.git</c> on its path.
    /// </returns>
    public TreeNotice? NoticeFor(ReadOnlySpan<byte> relative, bool contentChanged, long queued)
    {
        if (relative.IsEmpty || IsInGitDir(relative))
            return null;
        var end = TreePaths.FirstDotGitEnd(relative);
        if (end < 0)
            return contentChanged ? null : new TreeNotice(TreeNoticeKind.Entry, relative.ToArray(), queued);
        var dotGit = relative[..end];
        return IsInGitDir(dotGit) || (end < relative.Length && IsKept(dotGit))
            ? null
            : new TreeNotice(TreeNoticeKind.DotGit, dotGit.ToArray(), queued);
    }

    /// <summary>Gets <paramref name="fullPath"/> relative to the tree, as a notifier that names entries by their full
    /// paths reports them.</summary>
    /// <returns>Its bytes, or null when it's outside the tree, the tree itself, or not of the form relative paths
    /// take.</returns>
    public byte[]? RelativePath(string fullPath) =>
        TryGetRelativePath(fullPath, out var relative) ? TreePaths.FromText(relative) : null;

    /// <summary>Tells whether <paramref name="relative"/> is the git dir or in it.</summary>
    public bool IsInGitDir(ReadOnlySpan<byte> relative) =>
        _gitDirInTreeBytes is { } gitDir
        && relative.StartsWith(gitDir)
        && (relative.Length == gitDir.Length || relative[gitDir.Length] == (byte)'/');

    /// <summary>Tells whether <paramref name="relative"/> is one of the entries the session started with, which are
    /// all UTF-8.</summary>
    public bool IsKept(ReadOnlySpan<byte> relative) =>
        _kept.Count > 0 && Utf8.IsValid(relative) && _kept.Contains(Encoding.UTF8.GetString(relative));

    /// <summary>Finds what the <c>.git</c> file the session started with in <paramref name="directory"/> held then,
    /// when it's one of the linked worktrees' it keeps while it holds just that: the only <c>.git</c> file kept there,
    /// by whichever spelling names it.</summary>
    /// <param name="directory">The directory, relative to the tree (empty for the tree itself).</param>
    /// <param name="content">What it held, when the result is true.</param>
    public bool TryGetKeptFile(byte[] directory, [NotNullWhen(true)] out byte[]? content) =>
        _keptFiles.TryGetValue(directory, out content);

    /// <summary>Finds the directory a <c>.git</c> file points at when it's one host Git's <c>git submodule add</c> or
    /// <c>git worktree add</c> makes: a directory under the git dir's <c>modules/</c>, one directly in its
    /// <c>worktrees/</c>, or one under the <c>modules/</c> of such a linked worktree's directory, where Git puts that
    /// worktree's submodules.</summary>
    /// <param name="content">The file's content.</param>
    /// <param name="directory">The file's directory, relative to the tree (empty for the tree itself).</param>
    /// <returns>Where it points, for the caller to check that the names Git takes reach that directory, or null when
    /// it doesn't point under either, or isn't a <c>.git</c> file Git reads the same way.</returns>
    /// <remarks>As Git reads it: "gitdir: " and a path, absolute or relative to the file's directory, with trailing
    /// '\n' and '\r' dropped. A NUL or malformed UTF-8 refuses it, as does a directory whose path isn't UTF-8. Git
    /// writes a path with ".." only at the start of a relative one, and no "." in it, so any other refuses it: a ".."
    /// after a name that's a symlink climbs out of where the symlink leads, not back to where the text says. Empty
    /// names are skipped, as the kernel skips them.</remarks>
    public GitFileTarget? KeptGitFileTarget(ReadOnlySpan<byte> content, ReadOnlySpan<byte> directory)
    {
        if (_modules is null || _worktrees is null || content.IndexOf((byte)0) >= 0)
            return null;
        if (StrictUtf8.DecodeOrNull(content) is not { } text || StrictUtf8.DecodeOrNull(directory) is not { } at)
            return null;
        text = text.TrimEnd('\n', '\r');
        if (!text.StartsWith(GitFilePrefix, StringComparison.Ordinal) || text.Length == GitFilePrefix.Length)
            return null;
        var pointsAt = text[GitFilePrefix.Length..];
        var absolute = pointsAt.StartsWith('/');
        var up = 0;
        List<string> names = [];
        foreach (var name in pointsAt.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (name == "." || (name == ".." && (absolute || names.Count > 0)))
                return null;
            if (name == "..")
                up++;
            else
                names.Add(name);
        }

        var path = names;
        if (!absolute)
        {
            path = [.. Tree.Split('/', StringSplitOptions.RemoveEmptyEntries),
                .. at.Split('/', StringSplitOptions.RemoveEmptyEntries)];
            if (up > path.Count)
                return null;
            path.RemoveRange(path.Count - up, up);
            path.AddRange(names);
        }
        var target = "/" + string.Join('/', path);
        string area;
        string under;
        if (target.StartsWith(_modules, StringComparison.Ordinal))
            (area, under) = ("modules", _modules);
        else if (target.StartsWith(_worktrees, StringComparison.Ordinal))
            (area, under) = ("worktrees", _worktrees);
        else
            return null;
        if (target.Length == under.Length)
            return null;
        var within = target[under.Length..].Split('/');
        // Git names a linked worktree's directory with one name, and puts that worktree's submodules under its
        // modules/; a submodule's may take several names (its name may hold '/'). The scanner checks the names
        // against what's there.
        if (area == "worktrees" && within.Length != 1 && !(within.Length >= 3 && within[1] == "modules"))
            return null;
        return new GitFileTarget(
            target,
            absolute ? null : up,
            absolute ? [] : [.. names.Select(Encoding.UTF8.GetBytes)],
            area,
            [.. within.Select(Encoding.UTF8.GetBytes)]);
    }

    /// <summary>Names a moved <c>.git</c>: its name, then <see cref="QuarantineInfix"/> and the suffix in 16 hex
    /// digits, cut short to fit <see cref="MaxNameBytes"/>, and never a spelling of <c>.git</c> itself.</summary>
    /// <param name="name">The <c>.git</c>'s name.</param>
    /// <param name="suffix">The suffix: random, so no one can take the name first.</param>
    /// <returns>The name to move it to, in the same directory.</returns>
    public static byte[] QuarantineName(ReadOnlySpan<byte> name, ulong suffix)
    {
        var after = Encoding.ASCII.GetBytes(
            QuarantineInfix + suffix.ToString("x16", CultureInfo.InvariantCulture));
        var room = MaxNameBytes - after.Length;
        var kept = name;
        if (kept.Length > room)
        {
            // Cut before a whole code point, so one isn't split; a name that isn't UTF-8 is cut anywhere past three.
            var cut = room;
            for (var back = 0; back < 3 && cut > 0 && (name[cut] & 0xC0) == 0x80; back++)
                cut--;
            kept = name[..cut];
        }
        byte[] moved = [.. kept, .. after];
        // NTFS's rules read ".git" before a ':' or '\' as .git whatever follows, so such a name stays one.
        return TreePaths.IsDotGit(moved) ? [.. PlainQuarantineName, .. after] : moved;
    }

    /// <summary>Gets <paramref name="fullPath"/> relative to the tree.</summary>
    /// <returns>False when it's outside the tree, the tree itself, or not of the form relative paths take.</returns>
    private bool TryGetRelativePath(string fullPath, out string relative)
    {
        relative = "";
        if (!fullPath.StartsWith(_treePrefix, StringComparison.Ordinal))
            return false;
        var rest = fullPath.AsSpan(_treePrefix.Length).TrimEnd('/');
        if (rest.IsEmpty)
            return false;
        foreach (var range in rest.Split('/'))
        {
            if (rest[range] is "" or "." or "..")
                return false;
        }
        relative = rest.ToString();
        return true;
    }

    private static string Trim(string path) => path.Length > 1 ? path.TrimEnd('/') : path;
}
