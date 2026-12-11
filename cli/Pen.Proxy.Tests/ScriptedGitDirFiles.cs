using Microsoft.Win32.SafeHandles;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Platform;

namespace Pen.Proxy.Tests;

/// <summary>
/// Git dir files whose reads and stats a test scripts by path; any other path goes to the host's files, or reads as
/// missing when there's no host behind it.
/// </summary>
/// <param name="kind">What <see cref="KindOf"/> reports.</param>
/// <param name="host">The files unscripted paths go to, or null for none.</param>
internal sealed class ScriptedGitDirFiles(FileSystemKind kind, IGitDirFiles? host = null) : IGitDirFiles
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Queue<GitDirFileRead>> _reads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GitDirFileRead> _last = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FileStat> _stats = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _readCounts = new(StringComparer.Ordinal);

    /// <summary>Makes a read that found the whole file holding <paramref name="text"/>.</summary>
    public static GitDirFileRead Holding(string text, FileStat stat = default) =>
        Holding(System.Text.Encoding.UTF8.GetBytes(text), stat);

    /// <summary>Makes a read that found the whole file holding <paramref name="bytes"/>.</summary>
    public static GitDirFileRead Holding(byte[] bytes, FileStat stat = default) =>
        new(GitDirFileStatus.Read, bytes, stat with { Size = bytes.Length, Mode = stat.Mode == 0 ? 0x1A4 : stat.Mode });

    /// <summary>Gets a read that found nothing at the path.</summary>
    public static GitDirFileRead Missing => GitDirFileRead.Failed(GitDirFileStatus.Missing);

    /// <summary>Gets a read that found the file changing while it was read.</summary>
    public static GitDirFileRead Changed => GitDirFileRead.Failed(GitDirFileStatus.Changed);

    /// <summary>Queues what the next reads of a path find, in order; the last repeats once the rest are used.</summary>
    public void Script(string path, params GitDirFileRead[] reads)
    {
        lock (_lock)
        {
            if (!_reads.TryGetValue(path, out var queue))
                _reads[path] = queue = new();
            foreach (var read in reads)
                queue.Enqueue(read);
        }
    }

    /// <summary>Sets what a stat of a path finds, without reading it.</summary>
    public void SetStat(string path, FileStat stat)
    {
        lock (_lock)
            _stats[path] = stat;
    }

    /// <summary>Gets how many times a path was read.</summary>
    public int ReadsOf(string path)
    {
        lock (_lock)
            return _readCounts.GetValueOrDefault(path);
    }

    /// <summary>Gets or sets what runs with the path during each scripted read whose size was admitted.</summary>
    public Action<string>? DuringRead { get; set; }

    /// <summary>Gets the sizes each scripted read asked to admit, in order, and whether they were.</summary>
    public List<(string Path, long Size, bool IsAdmitted)> Admissions { get; } = [];

    public GitDirFileRead Read(string path, int maxLength, Func<long, bool>? admit = null)
    {
        GitDirFileRead read;
        lock (_lock)
        {
            if (!_reads.TryGetValue(path, out var queue))
                return host?.Read(path, maxLength, admit) ?? Missing;
            _readCounts[path] = _readCounts.GetValueOrDefault(path) + 1;
            if (queue.TryDequeue(out var next))
                _last[path] = next;
            read = _last.GetValueOrDefault(path, Missing);
        }

        if (read.Bytes is not { } bytes)
            return read;
        if (bytes.Length > maxLength)
            return GitDirFileRead.Failed(GitDirFileStatus.TooLarge);
        var isAdmitted = admit?.Invoke(bytes.Length) ?? true;
        lock (_lock)
            Admissions.Add((path, bytes.Length, isAdmitted));
        if (!isAdmitted)
            return GitDirFileRead.Failed(GitDirFileStatus.NotAdmitted);
        DuringRead?.Invoke(path);
        return read;
    }

    public byte[]? Read(SafeFileHandle file, int maxLength) =>
        host?.Read(file, maxLength) ?? throw new NotSupportedException("no host files behind the script");

    public bool TryStat(string path, out FileStat stat)
    {
        lock (_lock)
        {
            if (_stats.TryGetValue(path, out stat))
                return true;
        }
        stat = default;
        return host?.TryStat(path, out stat) ?? false;
    }

    public FileSystemKind KindOf(string path) => kind;

    public IReadOnlyList<string> FindSubmoduleGitDirs(string gitDir) => host?.FindSubmoduleGitDirs(gitDir) ?? [];
}
