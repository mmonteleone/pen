using System.Globalization;
using Pen.Platform;

namespace Pen.Projects;

/// <summary>A project's runtime dir under the state root, and the record of its main checkout there.</summary>
internal static class ProjectRuntime
{
    /// <summary>The file in a project's runtime dir that records its main checkout.</summary>
    internal const string ProjectDirFile = "project-dir";

    /// <summary>
    /// The file in a project's runtime dir that lists, one per line, the host dirs its sessions have mounted for the
    /// sandbox to write (<see cref="RecordSandboxDirs"/>).
    /// </summary>
    internal const string SandboxDirsFile = "sandbox-dirs";

    /// <summary>How long a start waits for another Pen to finish adding to the same sandbox-dirs.</summary>
    private static readonly TimeSpan SandboxDirsWait = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan SandboxDirsPoll = TimeSpan.FromMilliseconds(20);

    private const UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>
    /// Creates the project's runtime dir and records the main checkout's real path in its project-dir.
    /// </summary>
    /// <remarks>
    /// pen clean --stale uses the record to tell which keys belong to projects that were moved or deleted. Every
    /// command that resolves a project calls this, so active projects fill it in over time.
    /// </remarks>
    internal static void EnsureRuntimeDir(HostEnv host, Project project)
    {
        var runtimeDir = host.GetRuntimeDir(project.Key);
        Directory.CreateDirectory(host.StateRoot, Dir700);
        Directory.CreateDirectory(runtimeDir, Dir700);
        Directory.CreateDirectory(Path.Combine(runtimeDir, "sessions"), Dir700);
        WriteProjectDir(runtimeDir, project.RepoDir);
    }

    /// <summary>
    /// Writes <paramref name="repoDir"/> to project-dir unless it's already there, via temp file + rename.
    /// </summary>
    internal static void WriteProjectDir(string runtimeDir, string repoDir)
    {
        var path = Path.Combine(runtimeDir, ProjectDirFile);
        var content = repoDir + "\n";
        try
        {
            if (File.ReadAllText(path) == content)
                return;
        }
        catch (FileNotFoundException) { }
        var tmp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Adds the host dirs a session of <paramref name="project"/> mounts for the sandbox to write to the runtime dir's
    /// sandbox-dirs, unless they're already there, via temp file + rename.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The dirs are the project dir, the main checkout (which holds the common git dir) and, when it's outside both
    /// (a bare repo's worktree), the common git dir, which is mounted read-write too. Each line holds a dir's device
    /// and inode in decimal, then its path, separated by spaces (<see cref="ParseRecordedDir"/>), so the dir is still
    /// known once it's moved. A dir is recorded again when it's been replaced or moved, and lines are never removed:
    /// a dir a sandbox wrote once may still hold what it left there.
    /// </para>
    /// <para>
    /// Starts in different worktrees of a repo can run at once, so the read and rewrite hold sandbox-dirs.lock, and
    /// neither drops the other's line.
    /// </para>
    /// </remarks>
    /// <exception cref="PenException">
    /// Another Pen held the lock throughout the wait, or the file is there but can't be read.
    /// </exception>
    internal static void RecordSandboxDirs(string runtimeDir, Project project, TimeProvider clock)
    {
        List<string> dirs = [project.Dir];
        if (project.RepoDir != project.Dir)
            dirs.Add(project.RepoDir);
        if (project.CommonGitDir is { } common && !PathChecks.IsInside(project.Dir, common)
            && !PathChecks.IsInside(project.RepoDir, common))
        {
            dirs.Add(common);
        }

        var lockPath = Path.Combine(runtimeDir, SandboxDirsFile + ".lock");
        using var held = Retry.Poll(() => FileLock.TryTake(lockPath, exclusive: true), SandboxDirsPoll,
                SandboxDirsWait, clock)
            ?? throw new PenException(
                "another pen is still recording where this repo's sessions run", hint: "try again");
        var path = Path.Combine(runtimeDir, SandboxDirsFile);
        var recorded = ReadRecordLines(path)
            ?? throw new PenException($"can't read {Out.Field(path)}", hint: "move it aside, then try again");
        // A newline would split the path into two lines; Project.CheckAllowed refuses such a project dir anyway.
        var missing = dirs.Where(dir => !dir.Contains('\n'))
            .Select(FormatRecordedDir)
            .Where(line => !recorded.Contains(line, StringComparer.Ordinal))
            .ToList();
        if (missing.Count == 0)
            return;
        var tmp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllLines(tmp, [.. recorded, .. missing]);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Parses a line of sandbox-dirs or project-dir.</summary>
    /// <returns>
    /// The dir, with its device and inode when the line has them; null if the line is neither an absolute path nor a
    /// device, an inode and an absolute path.
    /// </returns>
    /// <remarks>A path starts with "/", so a line that does is a path alone, as project-dir holds.</remarks>
    internal static RecordedDir? ParseRecordedDir(string line)
    {
        if (line.StartsWith('/'))
            return new(line, null);
        var parts = line.Split(' ', 3);
        if (parts.Length < 3 || !parts[2].StartsWith('/'))
            return null;
        var invariant = CultureInfo.InvariantCulture;
        if (!ulong.TryParse(parts[0], NumberStyles.None, invariant, out var device)
            || !ulong.TryParse(parts[1], NumberStyles.None, invariant, out var inode))
        {
            return null;
        }
        return new(parts[2], (device, inode));
    }

    /// <summary>Formats a dir's sandbox-dirs line: device, inode and path, or the path alone if stat fails.</summary>
    /// <param name="dir">A real path, so its last component isn't followed.</param>
    private static string FormatRecordedDir(string dir) =>
        Native.Stat(dir, follow: false) is { IsDirectory: true } status
            ? string.Create(CultureInfo.InvariantCulture, $"{status.Device} {status.Inode} {dir}")
            : dir;

    /// <summary>Reads the lines of a record Pen keeps in a runtime dir, without blocking.</summary>
    /// <returns>
    /// Its non-empty lines; none if nothing is at the path; null if what's there isn't a regular file (a symlink
    /// isn't followed) or can't be read, including when the path can't be looked up (a runtime dir this user can't
    /// search, say).
    /// </returns>
    internal static IReadOnlyList<string>? ReadRecordLines(string path)
    {
        if (IsAbsent(path))
            return [];
        using var handle = Native.OpenRegularNoFollow(path);
        if (handle is null)
            return null;
        try
        {
            using var reader = new StreamReader(new FileStream(handle, FileAccess.Read));
            return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Whether nothing is at <paramref name="path"/>, not even a symlink.</summary>
    /// <remarks>
    /// Only ENOENT from lstat says so: Path.Exists also says no when the lookup is denied, which would make a record
    /// in a runtime dir Pen can't search look absent rather than unreadable. Where Pen can't stat, it falls back to
    /// that check.
    /// </remarks>
    private static bool IsAbsent(string path)
    {
        if (!Native.CanStat)
            return !PathChecks.ExistsOrIsLink(path);
        return Native.Stat(path, follow: false, out var missing) is null && missing;
    }
}

/// <summary>A dir Pen recorded in a runtime dir.</summary>
/// <param name="Path">Its path when it was recorded.</param>
/// <param name="Identity">Its device and inode then, or null if the record doesn't hold them.</param>
internal sealed record RecordedDir(string Path, (ulong Device, ulong Inode)? Identity);
