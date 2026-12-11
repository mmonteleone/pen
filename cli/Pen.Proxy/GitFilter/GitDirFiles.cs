using Microsoft.Win32.SafeHandles;
using Pen.Proxy.Platform;

namespace Pen.Proxy.GitFilter;

/// <summary>Reads git dir files on the host (see <see cref="IGitDirFiles"/>).</summary>
/// <remarks>
/// The open doesn't block and refuses a symlink at the name, the type is checked on the descriptor that's read, and
/// the size check and the read use that same descriptor, so swapping the file after a check changes nothing.
/// </remarks>
internal sealed class GitDirFiles : IGitDirFiles
{
    /// <summary>The largest file read where no other limit applies: far above any real config or ref.</summary>
    public const int MaxLength = 1024 * 1024;

    /// <summary>
    /// Gets or sets what <see cref="Read(string, int, Func{long, bool}?)"/> runs with the path once it has read the
    /// bytes, before it stats the file again. Null but in tests, which use it to change the file under the read.
    /// </summary>
    internal Action<string>? AfterRead { get; set; }

    /// <inheritdoc/>
    public GitDirFileRead Read(string path, int maxLength, Func<long, bool>? admit = null)
    {
        try
        {
            using var file = Native.OpenRegularNoFollow(path);
            if (file is null)
                return GitDirFileRead.Failed(GitDirFileStatus.NotRegular);
            var before = Native.StatOf(file);
            if (before.Size > maxLength)
                return GitDirFileRead.Failed(GitDirFileStatus.TooLarge);
            if (admit is not null && !admit(before.Size))
                return GitDirFileRead.Failed(GitDirFileStatus.NotAdmitted);
            var bytes = Read(file, (int)before.Size);
            AfterRead?.Invoke(path);
            var after = Native.StatOf(file);
            return bytes is not null && bytes.Length == after.Size && after.IsUnchangedFrom(before)
                ? new(GitDirFileStatus.Read, bytes, after)
                : GitDirFileRead.Failed(GitDirFileStatus.Changed);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return GitDirFileRead.Failed(GitDirFileStatus.Missing);
        }
        catch (UnauthorizedAccessException)
        {
            return GitDirFileRead.Failed(GitDirFileStatus.AccessDenied);
        }
        catch (IOException)
        {
            return GitDirFileRead.Failed(GitDirFileStatus.Failed);
        }
    }

    /// <inheritdoc/>
    public byte[]? Read(SafeFileHandle file, int maxLength)
    {
        var length = RandomAccess.GetLength(file);
        if (length > maxLength)
            return null;
        var bytes = new byte[length];
        var total = 0;
        while (total < bytes.Length)
        {
            var read = Native.ReadAt(file, bytes.AsSpan(total), total);
            if (read == 0)
                return bytes[..total];
            total += read;
        }

        // A byte past the size read means the file grew past what was checked.
        Span<byte> spare = stackalloc byte[1];
        return Native.ReadAt(file, spare, length) == 0 ? bytes : null;
    }

    /// <inheritdoc/>
    public bool TryStat(string path, out FileStat stat) => Native.TryStat(path, out stat);

    /// <inheritdoc/>
    /// <remarks>pen-proxy runs only on Linux; elsewhere, as when its tests run on macOS, nothing is known.</remarks>
    public FileSystemKind KindOf(string path)
    {
        if (!OperatingSystem.IsLinux())
            return FileSystemKind.Unknown;
        try
        {
            return FileSystemTypes.Classify(Native.FileSystemType(path));
        }
        catch (IOException)
        {
            return FileSystemKind.Unknown;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> FindSubmoduleGitDirs(string gitDir)
    {
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        List<string> found = [];
        Stack<(string Dir, string Relative)> pending = [];
        pending.Push((Path.Combine(gitDir, "modules"), "modules"));
        // A linked worktree's own submodules are under its entry's modules/.
        var worktrees = Path.Combine(gitDir, "worktrees");
        if (Directory.Exists(worktrees) && !IsSymlink(worktrees))
        {
            foreach (var entry in new DirectoryInfo(worktrees).EnumerateDirectories("*", options))
                pending.Push((Path.Combine(entry.FullName, "modules"), $"worktrees/{entry.Name}/modules"));
        }
        while (pending.TryPop(out var next))
        {
            if (!Directory.Exists(next.Dir) || IsSymlink(next.Dir))
                continue;
            foreach (var child in new DirectoryInfo(next.Dir).EnumerateDirectories("*", options))
            {
                var relative = next.Relative + "/" + child.Name;
                if (File.Exists(Path.Combine(child.FullName, "HEAD"))
                    && Directory.Exists(Path.Combine(child.FullName, "objects")))
                {
                    found.Add(relative);
                    pending.Push((Path.Combine(child.FullName, "modules"), relative + "/modules"));
                }
                else
                {
                    pending.Push((child.FullName, relative));
                }
            }
        }
        return found;
    }

    private static bool IsSymlink(string dir) => new DirectoryInfo(dir).LinkTarget is not null;
}
