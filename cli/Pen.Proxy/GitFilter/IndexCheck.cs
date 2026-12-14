using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Platform;
using Pen.Shared.Git;
using Pen.Shared.Text;

namespace Pen.Proxy.GitFilter;

/// <summary>
/// Checks each new index a rename would put in place of a git dir's index in an export: it must parse as Git reads it
/// (<see cref="IndexFile"/>), and each submodule entry (gitlink) in it must be one host Git already had.
/// </summary>
/// <remarks>
/// <para>
/// Host Git looks in a gitlink's path for a repo and runs Git there, with that repo's config, so the agent mustn't
/// add one. A gitlink is let through only if the index it would replace has it, or the git dir's index had it when
/// the export was opened (its baseline), so a submodule removed and restored in a session comes back. An index that
/// can't be read then, or now, adds no gitlinks to what's let through.
/// </para>
/// <para>
/// The gitlinks of the index being replaced are kept per git dir, by the file's device, inode, size and modification
/// time, so an index unchanged since it was last read isn't read again; once a checked index is in place, its
/// gitlinks are kept the same way. A host write that keeps all four leaves the kept gitlinks in use; Git always
/// writes a new index file and renames it into place.
/// </para>
/// <para>
/// Callers hold the stripe of the git dir's index path, so the checks and records for one git dir don't overlap, and
/// the export's index turn (<see cref="ExportFileSystem"/>), so one check runs at a time and the indexes it reads
/// whole are the only ones held.
/// </para>
/// </remarks>
internal sealed class IndexCheck
{
    private readonly string _root;
    private readonly IGitDirFiles _files;
    private readonly int _maxIndexSize;
    private readonly Dictionary<string, IReadOnlySet<string>> _baselines = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, KnownIndex> _current = new(StringComparer.Ordinal);

    /// <summary>Reads the baseline of each git dir's index.</summary>
    /// <param name="root">The export root, absolute.</param>
    /// <param name="gitDirs">The export's git dirs relative to the root ("" for the root itself).</param>
    /// <param name="files">What reads the indexes and the configs that give their object formats.</param>
    /// <param name="maxIndexSize">The largest index read, in bytes.</param>
    public IndexCheck(string root, IReadOnlyList<string> gitDirs, IGitDirFiles files, int maxIndexSize)
    {
        _root = root;
        _files = files;
        _maxIndexSize = maxIndexSize;
        foreach (var gitDir in gitDirs)
        {
            _baselines[gitDir] = GitDirObjectFormat.TryRead(files, ConfigDirOf(gitDir), out var format, out _)
                ? Current(gitDir, format)
                : FrozenSet<string>.Empty;
        }
    }

    /// <summary>Checks a new index for a git dir.</summary>
    /// <param name="gitDir">The git dir relative to the export root ("" for the root itself).</param>
    /// <param name="index">The new index, whole.</param>
    /// <param name="checkedIndex">What was read from it, when the result is true.</param>
    /// <param name="refusal">Why it can't replace the git dir's index, worded to follow its path.</param>
    /// <returns>Whether it can.</returns>
    public bool IsAllowed(
        string gitDir,
        ReadOnlySpan<byte> index,
        [NotNullWhen(true)] out CheckedIndex? checkedIndex,
        [NotNullWhen(false)] out string? refusal)
    {
        checkedIndex = null;
        if (!GitDirObjectFormat.TryRead(_files, ConfigDirOf(gitDir), out var format, out var error))
        {
            refusal = $"can't be checked, since the repo's object format can't be told: {error}";
            return false;
        }
        if (!IndexFile.TryReadGitlinks(index, format, out var gitlinks, out var failure))
        {
            refusal = $"isn't an index this can read as git would: {failure}";
            return false;
        }

        if (gitlinks.Count > 0)
        {
            var current = Current(gitDir, format);
            var baseline = _baselines.GetValueOrDefault(gitDir) ?? FrozenSet<string>.Empty;
            foreach (var gitlink in gitlinks)
            {
                if (current.Contains(gitlink) || baseline.Contains(gitlink))
                    continue;
                refusal = $"adds a submodule at {Fields.Escape(gitlink)}, which host git would look in for a repo, " +
                    "and neither the index it replaces nor the session's first has it";
                return false;
            }
        }

        checkedIndex = new CheckedIndex(format, gitlinks);
        refusal = null;
        return true;
    }

    /// <summary>Keeps a checked index's gitlinks as the git dir's current ones, once it's in place.</summary>
    /// <param name="gitDir">The git dir relative to the export root.</param>
    /// <param name="key">The file the index is in, as it was read.</param>
    /// <param name="checkedIndex">What was read from it.</param>
    public void Placed(string gitDir, IndexKey key, CheckedIndex checkedIndex) =>
        _current[gitDir] = new KnownIndex(key, checkedIndex.Format, checkedIndex.Gitlinks);

    /// <summary>Gets what tells an open index file apart from its other versions.</summary>
    /// <exception cref="IOException">The file can't be stat'ed.</exception>
    public static IndexKey KeyOf(SafeFileHandle file) =>
        new(Native.FileIdOf(file), RandomAccess.GetLength(file), File.GetLastWriteTimeUtc(file));

    /// <summary>Gets the gitlinks of a git dir's index now: none if it's missing or can't be read.</summary>
    private IReadOnlySet<string> Current(string gitDir, ObjectFormat format)
    {
        var path = Path.Join(PathOf(gitDir), "index");
        try
        {
            using var file = Native.OpenRegularNoFollow(path);
            if (file is null)
                return FrozenSet<string>.Empty;
            var key = KeyOf(file);
            if (_current.TryGetValue(gitDir, out var known) && known.Key == key && known.Format == format)
                return known.Gitlinks;
            var bytes = _files.Read(file, _maxIndexSize);
            var gitlinks = bytes is not null && IndexFile.TryReadGitlinks(bytes, format, out var found, out _)
                ? found
                : FrozenSet<string>.Empty;
            _current[gitDir] = new KnownIndex(key, format, gitlinks);
            return gitlinks;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return FrozenSet<string>.Empty;
        }
    }

    private string PathOf(string gitDir) => gitDir.Length == 0 ? _root : Path.Join(_root, gitDir);

    /// <summary>Gets the git dir whose config gives a git dir's object format (<see cref="Policy.ConfigDirOf"/>).
    /// </summary>
    private string ConfigDirOf(string gitDir) => PathOf(Policy.ConfigDirOf(gitDir));

    /// <summary>The gitlinks read from one version of a git dir's index.</summary>
    private sealed record KnownIndex(IndexKey Key, ObjectFormat Format, IReadOnlySet<string> Gitlinks);
}

/// <summary>What tells one version of an index file from another: its device and inode, size and time.</summary>
/// <param name="File">The file's device and inode.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="MTime">Its last write time, UTC.</param>
internal readonly record struct IndexKey(FileId File, long Size, DateTime MTime);

/// <summary>What a check read from a new index.</summary>
/// <param name="Format">The repo's object format it was read in.</param>
/// <param name="Gitlinks">Its gitlinks' paths.</param>
internal sealed record CheckedIndex(ObjectFormat Format, IReadOnlySet<string> Gitlinks);
