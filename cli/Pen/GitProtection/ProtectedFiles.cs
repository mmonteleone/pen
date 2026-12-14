using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text;
using Pen.Platform;
using Pen.Sessions;
using Pen.Shared.Text;

namespace Pen.GitProtection;

/// <summary>
/// Saves copies of the protected files at a docker session's start and reads the manifest that lists them; a
/// <see cref="ProtectedFileRestore"/> puts them back at its end.
/// </summary>
/// <remarks>
/// <para>
/// The copies exist since containers the agent starts in Docker-in-Docker can reach files in the git dirs past the git
/// filter (through a non-recursive bind of the project), and a single-file mount can be got past (case variants of the
/// name, on a case-insensitive filesystem). Other sessions save none: the filter refuses each write to these files in
/// the git dirs, and their config may include no file in the project. They live in the session dir, which nothing
/// mounts into the agent or dind. Files over the 1 MB read cap are refused rather than saved in part: a config that
/// size was refused already, and no real commondir or .git file comes near it.
/// </para>
/// <para>
/// Like the rest of the check, everything here reads files directly and never runs git. Checks made just before a
/// write can still race with another session's agent; the last component is never followed regardless.
/// </para>
/// </remarks>
internal static class ProtectedFiles
{
    /// <summary>The mode of a copy, and of a changed version kept beside a protected file.</summary>
    internal const UnixFileMode File600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private const UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const int ManifestVersion = 1;
    private const string DamagedManifest = "the saved list of protected files is damaged";

    /// <summary>
    /// Saves the files in <paramref name="mounts"/> marked Verify for the docker session that's starting, refusing the
    /// session if one can't be saved whole. The caller has checked <see cref="RequireSessionDirOutside"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Messages are relative to the project dir. <paramref name="open"/> is the project's other open sessions whose
    /// end checks .git in full (<see cref="SessionRegistry.FindOpenFullyChecked"/>), and
    /// <paramref name="unlistedModules"/> the module repos there now that an open session didn't list at its start
    /// (<see cref="ModuleBaseline"/>).
    /// </para>
    /// <para>
    /// A file <paramref name="open"/> sessions already saved keeps their copy, the oldest that still has one: its
    /// agent may have changed the file since, and this session's end would otherwise put that change back after that
    /// session's end had removed it. The file on disk is only taken when no session has a copy, which means none
    /// could have changed it since the last one put it back. The same file can have another name by now (an agent's
    /// rename on a case-insensitive filesystem), so they're matched by what each name resolves to today. A session
    /// that adopted a file hands that on, since its copy is whatever was there. The manifest goes last, through a
    /// rename, so its presence means the copies are complete.
    /// </para>
    /// </remarks>
    public static void Save(
        SessionDir session,
        IReadOnlyList<Mount> mounts,
        string dir,
        IReadOnlyList<SessionDir> open,
        IReadOnlyList<string> unlistedModules)
    {
        var older = ReadOlder(open);
        Directory.CreateDirectory(session.ProtectedDir, Dir700);
        try
        {
            var files = SaveCopies(session, mounts, dir, older, unlistedModules);
            var dirs = mounts.Where(m => m.ReadOnly && !m.Verify && Directory.Exists(m.Path))
                .Select(m => m.Path)
                .ToList();
            var temporary = session.ProtectedManifest + ".tmp";
            File.WriteAllText(temporary, Serialize(new(files, dirs)));
            File.Move(temporary, session.ProtectedManifest);
        }
        catch
        {
            // They can hold secrets (a token in a remote's URL), and this session won't end to remove them.
            Directory.Delete(session.ProtectedDir, recursive: true);
            throw;
        }
    }

    /// <summary>
    /// Refuses a session whose dir would be inside the sandbox: in <paramref name="dir"/>, the project, or in one of
    /// <paramref name="mounts"/>.
    /// </summary>
    /// <remarks>Project.CheckAllowed covers the project dir; this covers every mount, the common git dir among them.
    /// </remarks>
    /// <exception cref="PenException">It would be.</exception>
    public static void RequireSessionDirOutside(SessionDir session, IReadOnlyList<Mount> mounts, string dir)
    {
        var realSession = Native.RealPath(session.Path) ?? session.Path;
        if (PathChecks.IsInside(dir, realSession) || mounts.Any(m => PathChecks.IsInside(m.Path, realSession)))
        {
            throw new PenException($"refusing to run in {Out.Field(dir)}: pen's " +
                $"session dir {Out.Field(realSession)} would be inside the sandbox");
        }
    }

    /// <summary>Writes a copy of each file in <paramref name="mounts"/> marked Verify into the protected dir.</summary>
    /// <returns>The saved files, in mount order; each copy is named by its index.</returns>
    private static List<ProtectedFile> SaveCopies(
        SessionDir session,
        IReadOnlyList<Mount> mounts,
        string dir,
        OlderSessions older,
        IReadOnlyList<string> unlistedModules)
    {
        var files = new List<ProtectedFile>();
        var records = new WorktreeRecords(session.RuntimeDir);
        foreach (var mount in mounts.Where(m => m.Verify))
        {
            var real = RequireRealPath(dir, mount.Path);
            var baseline = ReadBaseline(dir, real, older.Files);
            var copy = files.Count.ToString(CultureInfo.InvariantCulture);
            WriteNew(Path.Combine(session.ProtectedDir, copy), baseline.Bytes, File600);
            files.Add(new(real, copy, baseline.Mode, IsAdopted(real, baseline.Bytes, older, unlistedModules, records)));
        }
        return files;
    }

    /// <summary>Tells whether an exception reading a manifest means it's missing or damaged.</summary>
    internal static bool IsDamage(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or JsonException or PenException
            or KeyNotFoundException or InvalidOperationException or FormatException;

    /// <summary>Reads the session's manifest, before its files are put back.</summary>
    /// <returns>The manifest, or null for a session that has none.</returns>
    /// <remarks>Throws if it can't be read; <see cref="IsDamage"/> holds for the usual causes.</remarks>
    public static ProtectedManifest? Read(SessionDir session) =>
        File.Exists(session.ProtectedManifest) ? Parse(File.ReadAllText(session.ProtectedManifest)) : null;

    /// <summary>Reads what the session recorded at its start, whether or not its files have been put back.</summary>
    /// <returns>The record, or null if it has no such record, or none that can be read.</returns>
    /// <remarks>
    /// The manifest is tried before the restored manifest, since a session's manifest is moved from the first to the
    /// second once its files are put back.
    /// </remarks>
    private static ProtectedManifest? ReadRecord(SessionDir session)
    {
        try
        {
            try
            {
                if (Read(session) is { } manifest)
                    return manifest;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                // The manifest was moved to the restored manifest just now.
            }
            return File.Exists(session.RestoredManifest) ? Parse(File.ReadAllText(session.RestoredManifest)) : null;
        }
        catch (Exception exception) when (IsDamage(exception))
        {
            return null;
        }
    }

    /// <summary>Reads what the session-end check goes by: what the session recorded at its start.</summary>
    /// <returns>The record, or an empty one if there's none that can be read.</returns>
    /// <remarks>
    /// A session with no readable record vouches for no config.worktree, as one from a Pen that didn't record its
    /// module repos keeps none of them.
    /// </remarks>
    public static ProtectedManifest AtStart(SessionDir session) => ReadRecord(session) ?? new([], []);

    /// <summary>Writes a manifest as indented JSON with a trailing newline.</summary>
    internal static string Serialize(ProtectedManifest manifest)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", ManifestVersion);
            writer.WriteStartArray("files");
            foreach (var file in manifest.Files)
            {
                writer.WriteStartObject();
                writer.WriteString("path", RequireEncodable(file.Path));
                writer.WriteString("copy", file.Copy);
                writer.WriteNumber("mode", (int)file.Mode);
                writer.WriteBoolean("adopted", file.Adopted);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteStartArray("readOnlyDirs");
            foreach (var dir in manifest.ReadOnlyDirs)
                writer.WriteStringValue(RequireEncodable(dir));
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    /// <summary>Reads a manifest written by <see cref="Serialize"/>.</summary>
    /// <exception cref="PenException">
    /// It's from another version of Pen, a path, directory or copy's name isn't a string (a JSON null included), or
    /// one isn't in the shape <see cref="Save"/> writes it.
    /// </exception>
    internal static ProtectedManifest Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("version").GetInt32() != ManifestVersion)
            throw new PenException("the saved list of protected files is from another version of pen");
        var files = new List<ProtectedFile>();
        foreach (var entry in root.GetProperty("files").EnumerateArray())
        {
            var copy = ReadString(entry.GetProperty("copy"));
            if (copy.Length == 0 || !copy.All(char.IsAsciiDigit))
                throw new PenException(DamagedManifest);
            var path = ReadPath(entry.GetProperty("path"));
            var mode = (UnixFileMode)(entry.GetProperty("mode").GetInt32() & 0xFFF);
            files.Add(new(path, copy, mode, entry.GetProperty("adopted").GetBoolean()));
        }
        return new(files, [.. root.GetProperty("readOnlyDirs").EnumerateArray().Select(ReadPath)]);
    }

    /// <summary>
    /// Reads a string from a manifest, where a JSON null or any other type is damage, not a missing value.
    /// </summary>
    /// <exception cref="PenException">It isn't a string.</exception>
    private static string ReadString(JsonElement element) =>
        element.ValueKind == JsonValueKind.String && element.GetString() is { } text
            ? text
            : throw new PenException(DamagedManifest);

    /// <summary>
    /// Reads a file's or read-only directory's path from a manifest, which must be in the shape of a real path, as
    /// <see cref="Save"/> writes them: absolute, with no empty, "." or ".." component, no trailing slash and no NUL,
    /// and not the root, which is never a protected file or a read-only mount.
    /// </summary>
    /// <exception cref="PenException">It's in any other shape, or isn't a string.</exception>
    /// <remarks>
    /// Directories are matched by name (<see cref="PathChecks.IsInside"/>), so one such as "/" or "" would contain
    /// every path and vouch for any config.worktree; a file's path that isn't absolute can't be put back.
    /// </remarks>
    private static string ReadPath(JsonElement element)
    {
        var path = ReadString(element);
        var isRealPathShape = Path.IsPathFullyQualified(path)
            && path.Length > 1
            && !path.Contains('\0')
            && path[1..].Split('/').All(component => component is not ("" or "." or ".."));
        return isRealPathShape ? path : throw new PenException(DamagedManifest);
    }

    /// <summary>
    /// What open sessions have saved: their files by what each path resolves to now, oldest session first; the files
    /// any of them adopted; each one's read-only directories; and whether one has no record to go by.
    /// </summary>
    /// <remarks>
    /// A session that has put its files back is still here, as its agent may have planted what its check hasn't
    /// reached yet, but its copies are gone, so the next session's are what count.
    /// </remarks>
    private sealed record OlderSessions(
        Dictionary<string, List<SavedCopy>> Files,
        HashSet<string> Adopted,
        List<IReadOnlyList<string>> ReadOnlyDirs,
        bool Unrecorded);

    /// <summary>An open session's saved file.</summary>
    private sealed record SavedCopy(SessionDir Session, ProtectedFile File);

    /// <summary>Reads what <paramref name="open"/> sessions have saved.</summary>
    private static OlderSessions ReadOlder(IReadOnlyList<SessionDir> open)
    {
        var files = new Dictionary<string, List<SavedCopy>>(StringComparer.Ordinal);
        var adopted = new HashSet<string>(StringComparer.Ordinal);
        var readOnly = new List<IReadOnlyList<string>>();
        var unrecorded = false;
        foreach (var session in open.OrderBy(session => session.ReadStarted() ?? DateTime.MaxValue))
        {
            var manifest = ReadRecord(session);
            if (manifest is null)
            {
                // A session's record is written before its compose.yaml and deleted after it (by then as
                // restored-manifest.json), so one that's still open with no record is from an older Pen or damaged,
                // and its agent could still write.
                unrecorded |= session.IsOpen();
                continue;
            }
            readOnly.Add(manifest.ReadOnlyDirs);
            foreach (var file in manifest.Files)
            {
                var real = Native.RealPath(file.Path) ?? file.Path;
                if (!files.TryGetValue(real, out var saved))
                    files[real] = saved = [];
                saved.Add(new(session, file));
                if (file.Adopted)
                    adopted.Add(real);
            }
        }
        return new(files, adopted, readOnly, unrecorded);
    }

    /// <summary>
    /// Tells whether <paramref name="path"/> is a file an open session's agent could have made: one in a module repo
    /// an open session didn't list, one a session adopted, or a config.worktree none saved where one could write,
    /// unless it's Git's own copy in an entry pen worktree add made.
    /// </summary>
    /// <param name="path">The file's real path.</param>
    /// <param name="saved">The bytes this session saved for it, which a record has to vouch for.</param>
    /// <param name="older">What the open sessions saved.</param>
    /// <param name="unlistedModules">The module repos an open session didn't list at its start.</param>
    /// <param name="records">The records of the worktree entries pen worktree add made.</param>
    /// <remarks>
    /// The session-end check quarantines a module repo the session didn't list, so nothing in it is put back. A
    /// session adopted a file only in a repo it didn't list, which this one doesn't list either, or a config.worktree.
    /// Being read-only in one session says nothing about the others. A record is matched against the bytes saved, not
    /// the file read again, so what's put back at the end is the copy it vouched for.
    /// </remarks>
    private static bool IsAdopted(
        string path,
        byte[] saved,
        OlderSessions older,
        IReadOnlyList<string> unlistedModules,
        WorktreeRecords records)
    {
        if (unlistedModules.Any(repo => PathChecks.IsInside(repo, path)))
            return true;
        if (older.Adopted.Contains(path))
            return true;
        if (!string.Equals(Path.GetFileName(path), "config.worktree", StringComparison.OrdinalIgnoreCase))
            return false;
        if (older.Files.ContainsKey(path))
            return false;
        var couldWrite = older.Unrecorded
            || older.ReadOnlyDirs.Any(dirs => !dirs.Any(d => PathChecks.IsInside(d, path)));
        return couldWrite && !records.Vouches(path, saved);
    }

    /// <summary>
    /// Reads what to save for <paramref name="path"/>: the oldest open session's copy that's still there, or else
    /// the file on disk.
    /// </summary>
    /// <exception cref="PenException">The file on disk can't be read or saved whole.</exception>
    private static RegularFile ReadBaseline(string dir, string path, Dictionary<string, List<SavedCopy>> saved)
    {
        if (ReadOldestCopy(saved.GetValueOrDefault(path) ?? []) is { } copy)
            return copy;
        try
        {
            return Native.ReadProtected(path)
                ?? throw new PenException($"refusing to run in {Out.Field(dir)}: pen can't save a copy " +
                    $"of {PathChecks.FormatPath(dir, path)}: it isn't a regular file of at most 1 MB, so it " +
                    "couldn't be restored at the end of the session",
                    hint: "inspect it and remove it, then try again");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new PenException($"refusing to run in {Out.Field(dir)}: pen can't read " +
                $"{PathChecks.FormatPath(dir, path)} to save a copy of it",
                hint: "fix its permissions, then try again");
        }
    }

    /// <summary>Reads the oldest of <paramref name="saved"/>'s copies that's still there.</summary>
    /// <param name="saved">One file's copies, oldest session first.</param>
    /// <returns>The copy's bytes with the file's mode as saved, or null when every one has been put back.</returns>
    private static RegularFile? ReadOldestCopy(IReadOnlyList<SavedCopy> saved)
    {
        foreach (var older in saved)
        {
            try
            {
                var copy = Native.ReadProtected(Path.Combine(older.Session.ProtectedDir, older.File.Copy));
                if (copy is not null)
                    return new(copy.Bytes, older.File.Mode);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // That session has put its files back.
            }
        }
        return null;
    }

    /// <summary>
    /// Finds the files <paramref name="open"/> sessions saved that differ on disk, in bytes or mode, from the oldest
    /// copy still saved: the version the session-end checks would put back.
    /// </summary>
    /// <returns>
    /// The files that differ, are gone or aren't regular files any more, or whose copies are all gone, in no set order;
    /// null when an open session has no record to go by.
    /// </returns>
    /// <remarks>
    /// <para>
    /// For host Git run while the sessions are paused, so nothing can write meanwhile. A file is read at each name
    /// the sessions saved it under, never through a symlink, so an edit through another spelling of the name on a
    /// case-insensitive filesystem (.git/CONFIG for .git/config) shows as a difference. A file a session adopted
    /// (one in a module repo, or a late config.worktree) is compared with the copy taken when it was adopted, which an
    /// agent may have written, so "unchanged" doesn't vouch for it; callers that need that (pen worktree add and
    /// remove) rely on the vouching record and the quarantine.
    /// </para>
    /// <para>
    /// A file in a worktree's entry in <paramref name="commonGitDir"/> whose entry directory is gone (the worktree was
    /// removed while a session that saved it was open) isn't a change: with no entry, Git reads none of it. A file
    /// gone from an entry that's still there is.
    /// </para>
    /// </remarks>
    internal static IReadOnlyList<string>? FindChangedSinceSaved(IReadOnlyList<SessionDir> open, string? commonGitDir)
    {
        var older = ReadOlder(open);
        if (older.Unrecorded)
            return null;
        var changed = new List<string>();
        foreach (var saved in older.Files.Values)
        {
            var baseline = ReadOldestCopy(saved);
            foreach (var path in saved.Select(copy => copy.File.Path).Distinct(StringComparer.Ordinal))
            {
                if (IsInRemovedWorktreeEntry(path, commonGitDir))
                    continue;
                if (baseline is null || !Matches(path, baseline))
                    changed.Add(path);
            }
        }
        return changed;
    }

    /// <summary>
    /// Tells whether <paramref name="path"/> is below &lt;common git dir&gt;/worktrees/&lt;entry&gt; and that entry's
    /// directory is gone, by lstat.
    /// </summary>
    /// <returns>False whenever the entry is there or its absence can't be established.</returns>
    private static bool IsInRemovedWorktreeEntry(string path, string? commonGitDir)
    {
        if (commonGitDir is null)
            return false;
        var worktrees = Path.Combine(commonGitDir, "worktrees");
        if (path == worktrees || !PathChecks.IsInside(worktrees, path))
            return false;
        var name = path[(worktrees.Length + 1)..].Split('/')[0];
        var entry = Path.Combine(worktrees, name);
        if (path == entry)
            return false;
        return Native.Stat(entry, follow: false, out var missing) is null && missing;
    }

    /// <summary>Tells whether the regular file at <paramref name="path"/> has exactly this content and mode.</summary>
    private static bool Matches(string path, RegularFile expected)
    {
        try
        {
            return Native.ReadProtected(path) is { } current
                && current.Mode == expected.Mode
                && current.Bytes.AsSpan().SequenceEqual(expected.Bytes);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Resolves <paramref name="path"/> as it is on disk, which may differ from it only in case.</summary>
    /// <exception cref="PenException">
    /// It resolves anywhere else, which means a symlink was swapped in since it was checked, or it's gone.
    /// </exception>
    private static string RequireRealPath(string dir, string path)
    {
        var real = Native.RealPath(path);
        if (real is null || !string.Equals(real, path, StringComparison.OrdinalIgnoreCase))
        {
            throw new PenException($"refusing to run in {Out.Field(dir)}: {PathChecks.FormatPath(dir, path)} " +
                "isn't where pen expected it (a symlink, or it's gone)", hint: "inspect it, then try again");
        }

        return real;
    }

    /// <summary>Checks that a path can be written to the manifest and read back the same, and returns it.</summary>
    /// <remarks>Paths reach here from the file system, as valid UTF-16; one that isn't is refused.</remarks>
    private static string RequireEncodable(string path)
    {
        try
        {
            _ = StrictUtf8.Encoding.GetByteCount(path);
        }
        catch (ArgumentException)
        {
            throw new PenException($"pen can't record the path {Out.Field(path)}: it isn't valid text");
        }
        return path;
    }

    /// <summary>Creates a file with exactly this content and mode.</summary>
    /// <remarks>Fails if anything is there, a dangling symlink included.</remarks>
    internal static void WriteNew(string path, byte[] bytes, UnixFileMode mode)
    {
        using var stream = new FileStream(path,
            new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = File600 });
        stream.Write(bytes);
        stream.Flush();
        File.SetUnixFileMode(stream.SafeFileHandle, mode);
    }

    /// <summary>
    /// Creates the file <paramref name="name"/> in the directory open as <paramref name="directory"/> with exactly
    /// this content and mode, as <see cref="WriteNew"/> does by path (<see cref="Native.CreateNewIn"/>).
    /// </summary>
    /// <remarks>Fails if anything has the name, a dangling symlink included.</remarks>
    internal static void WriteNewIn(SafeHandle directory, string name, byte[] bytes, UnixFileMode mode)
    {
        using var handle = Native.CreateNewIn(directory, name);
        RandomAccess.Write(handle, bytes, 0);
        File.SetUnixFileMode(handle, mode);
    }
}
