using Microsoft.Win32.SafeHandles;
using Pen.Egress;
using Pen.Platform;
using Pen.Sessions;
using Pen.Shared.Control;

namespace Pen.Masking;

/// <summary>
/// What a session's end reports of the paths it protected: each protected path that isn't what it was at the start,
/// each protected file that was made, and each protected path that lost its protection while the session ran, or that
/// which paths did can't be told.
/// </summary>
/// <remarks>
/// <para>
/// A read-only mount can't keep everything out: on a host whose file system folds names another spelling of a
/// protected file gets past its mount, a protected file that was missing has none, and a path the host replaces or
/// removes loses its mount until pen-proxy has it protected again, while whatever the agent opened there meanwhile
/// stays writable to it until the session ends. So the end lists the paths pen-proxy's record says lost their
/// protection (<see cref="ProtectRecord"/>), saying it can't tell where that record can't be trusted; and compares
/// each protected path with what it was at the start (<see cref="SessionDir.ProtectedFilesRecord"/>), since the record
/// is only as new as pen-proxy's last look: a path replaced after it, or while no run of pen-proxy watched, is one
/// whose mount was lost all the same, unless it was replaced again by what it was, which a rename on the host can do.
/// </para>
/// <para>
/// It changes nothing, so it leaves nothing for a check again: a path it can't look at is reported as such. Each path
/// is reached from the project dir, held open once it's found to be the directory the session pinned
/// (<see cref="SessionDir.ReadTrustedRoots"/>), through descriptors, never following a symlink.
/// </para>
/// </remarks>
/// <param name="Paths">The protected paths that aren't what they were, were made, or couldn't be looked at, in
/// ordinal order of their paths.</param>
/// <param name="PathsNotChecked">Why no protected path could be looked at, escaped for printing, or null.</param>
/// <param name="Lost">The protected paths that lost their protection, in the record's order.</param>
/// <param name="Doubt">Why which protected paths lost their protection can't be told, or null where it can.</param>
internal sealed record ProtectReport(
    IReadOnlyList<ProtectedPathFinding> Paths,
    string? PathsNotChecked,
    IReadOnlyList<LostProtectedPath> Lost,
    ProtectRecordDoubt? Doubt)
{
    /// <summary>Gets whether there's nothing to say.</summary>
    public bool IsEmpty => Paths.Count == 0 && PathsNotChecked is null && Lost.Count == 0 && Doubt is null;

    /// <summary>Makes the report of <paramref name="session"/>, whose project dir is <paramref name="projectDir"/>.
    /// </summary>
    /// <param name="session">The session, whose containers are gone.</param>
    /// <param name="projectDir">The project dir its env records, or null where it records none.</param>
    /// <returns>The report, or null for a session that protected nothing, as one an older Pen started.</returns>
    /// <remarks>
    /// Whether the session made a path read-only, so its proxy kept a record, is read from what its start recorded
    /// of them, which lists each path its proxy.json makes read-only, and from proxy.json, so neither alone being
    /// unreadable or missing silences the report. What it can't read in the project, it says it couldn't.
    /// </remarks>
    /// <exception cref="IOException">The session's own records can't be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The session's own records may not be read.</exception>
    public static ProtectReport? Make(SessionDir session, string? projectDir) =>
        Make(session, projectDir, OperatingSystem.IsMacOS());

    /// <summary>Makes the report as <see cref="Make(SessionDir, string?)"/> does, on a host that's macOS or not
    /// (<paramref name="macOS"/>).</summary>
    internal static ProtectReport? Make(SessionDir session, string? projectDir, bool macOS)
    {
        var atStart = session.ReadProtectedPaths();
        var protectsPaths = atStart is { MadeAnyReadOnly: true } || session.ReadProtectsPaths();
        if (atStart is null && !protectsPaths)
            return null;

        List<ProtectedPathFinding> findings = [];
        string? notChecked = null;
        if (atStart is { } paths && paths.Files.Count + paths.Dirs.Count > 0)
        {
            if (projectDir is null)
                notChecked = "the session's record of its project is damaged";
            else
                notChecked = CheckPaths(projectDir, paths, session.ReadTrustedRoots(), macOS, findings);
        }
        findings.Sort((a, b) => string.CompareOrdinal(a.RelativePath, b.RelativePath));

        if (!protectsPaths)
            return new(findings, notChecked, [], null);
        var dirs = atStart?.Dirs.Select(dir => dir.RelativePath).ToHashSet(StringComparer.Ordinal) ?? [];
        var files = atStart?.Files.Where(file => file.AtStart is not null).Select(file => file.RelativePath)
            .ToHashSet(StringComparer.Ordinal) ?? [];
        var reading = session.ReadProtectRecord();
        List<LostProtectedPath> lost = [];
        foreach (var entry in reading.Record?.Paths ?? [])
        {
            // A read-only path that isn't a file the start recorded is a directory.
            if (entry.Lost is { } how)
                lost.Add(new(entry.Path, dirs.Contains(entry.Path) || !files.Contains(entry.Path), how));
        }
        return new(findings, notChecked, lost, FindDoubt(reading, session.ReadProxyLastStart()));
    }

    /// <summary>Tells why the record can't say which paths lost their protection, if it can't.</summary>
    /// <param name="reading">The record, as read.</param>
    /// <param name="lastStart">When the proxy's container last started, in nanoseconds since the Unix epoch by Docker's
    /// clock, or null where that isn't known.</param>
    internal static ProtectRecordDoubt? FindDoubt(ProtectRecordReading reading, long? lastStart)
    {
        switch (reading.Outcome)
        {
            case ProtectRecordOutcome.Missing:
                return ProtectRecordDoubt.Missing;
            case ProtectRecordOutcome.Unreadable:
                return ProtectRecordDoubt.Unreadable;
            case ProtectRecordOutcome.Damaged:
                return ProtectRecordDoubt.Damaged;
            case ProtectRecordOutcome.Incomplete:
                return ProtectRecordDoubt.Incomplete;
        }
        if (reading.Record is not { } record)
            return ProtectRecordDoubt.Damaged;
        if (record.Paths.Any(entry => entry.State is ProtectMountState.Unknown))
            return ProtectRecordDoubt.NeverLooked;
        if (lastStart is not { } started)
            return ProtectRecordDoubt.StartUnknown;
        // pen-proxy takes its run's start after its container's, by the same clock, the machine's that runs Docker.
        var runStarted = (record.RunStarted - DateTimeOffset.UnixEpoch).Ticks * 100;
        return runStarted < started ? ProtectRecordDoubt.Stale : null;
    }

    /// <summary>Compares each of <paramref name="paths"/> with what it was at the start, adding what's to report to
    /// <paramref name="findings"/>.</summary>
    /// <returns>Why none could be looked at, escaped for printing, or null.</returns>
    private static string? CheckPaths(
        string projectDir,
        ProtectedPathsAtStart paths,
        IReadOnlyDictionary<string, PinnedDir>? pins,
        bool macOS,
        List<ProtectedPathFinding> findings)
    {
        SafeFileHandle? root = null;
        try
        {
            if (pins is not null && pins.TryGetValue(projectDir, out var pin))
            {
                root = Native.OpenDirectoryToSearch(projectDir);
                if (root is null || Native.StatOpenFile(root) is not { IsDirectory: true } status
                    || !pin.IsSameRoot(status))
                {
                    // The pinned directory that can't be opened (macOS opens it only with search permission), or one
                    // in its place.
                    if (Native.Stat(projectDir, follow: true) is { } now && pin.IsSameRoot(now))
                        return $"pen can't enter {Out.Field(projectDir)}";
                    return $"{Out.Field(projectDir)} isn't the directory the session started in any more";
                }
            }
            foreach (var dir in paths.Dirs)
            {
                if (CheckDir(root, projectDir, dir, macOS) is { } finding)
                    findings.Add(finding);
            }
            foreach (var file in paths.Files)
            {
                if (CheckFile(root, projectDir, file, macOS) is { } finding)
                    findings.Add(finding);
            }
            return null;
        }
        finally
        {
            root?.Dispose();
        }
    }

    /// <summary>Tells whether <paramref name="dir"/> is still the directory it was at the start.</summary>
    /// <param name="root">The project dir, held open, or null to open it as named, for a session that pinned none.
    /// </param>
    /// <param name="projectDir">The project dir's path.</param>
    /// <param name="dir">The directory, as the start recorded it.</param>
    /// <param name="macOS">Whether the host is macOS, where a birth time tells nothing (<see cref="IsSame"/>).</param>
    /// <returns>What to report, or null where it's the directory it was.</returns>
    private static ProtectedPathFinding? CheckDir(
        SafeFileHandle? root, string projectDir, ProtectedDirRecord dir, bool macOS)
    {
        try
        {
            return Look(root, projectDir, dir.RelativePath) switch
            {
                null => new(dir.RelativePath, true, ProtectedPathChange.Gone, null),
                { IsDirectory: true } now when IsSame(dir.Device, dir.Inode, dir.BirthTime, now, macOS) => null,
                _ => new(dir.RelativePath, true, ProtectedPathChange.Replaced, null),
            };
        }
        catch (UnauthorizedAccessException error)
        {
            return new(dir.RelativePath, true, ProtectedPathChange.NotChecked, Out.DescribePermissionDenied(error));
        }
        catch (IOException error)
        {
            return new(dir.RelativePath, true, ProtectedPathChange.NotChecked, Out.Field(error.Message));
        }
    }

    /// <summary>Compares <paramref name="file"/> with what it was at the start.</summary>
    /// <param name="root">The project dir, held open, or null to open it as named, for a session that pinned none.
    /// </param>
    /// <param name="projectDir">The project dir's path.</param>
    /// <param name="file">The file, as the start recorded it.</param>
    /// <param name="macOS">Whether the host is macOS, where a birth time tells nothing (<see cref="IsSame"/>).</param>
    /// <returns>What to report, or null where it's as it was, or still missing.</returns>
    private static ProtectedPathFinding? CheckFile(
        SafeFileHandle? root, string projectDir, ProtectedFileRecord file, bool macOS)
    {
        var path = Path.Combine(projectDir, file.RelativePath);
        var name = Path.GetFileName(path);
        try
        {
            // Null where a directory on the way is gone, so nothing is at the path.
            using var parent = Native.OpenParentBelowIfThere(root, projectDir, path);
            var now = parent is null ? null : StatIn(parent, name);
            if (file.AtStart is not { } atStart)
                return now is null ? null : new(file.RelativePath, false, ProtectedPathChange.Created, null);
            if (parent is null || now is not { } found)
                return new(file.RelativePath, false, ProtectedPathChange.Gone, null);
            if (found is not { IsRegularFile: true, IsSymlink: false }
                || !IsSame(atStart.Device, atStart.Inode, atStart.BirthTime, found, macOS))
            {
                return new(file.RelativePath, false, ProtectedPathChange.Replaced, null);
            }
            using var handle = Native.OpenProtectedIn(parent, name, write: false);
            // Swapped between the look and the open.
            if (handle is null || Native.StatOpenFile(handle) is not { } opened
                || !IsSame(atStart.Device, atStart.Inode, atStart.BirthTime, opened, macOS))
            {
                return new(file.RelativePath, false, ProtectedPathChange.Replaced, null);
            }
            return ProtectedFileState.Read(handle).Content == atStart.Content
                ? null
                : new(file.RelativePath, false, ProtectedPathChange.Changed, null);
        }
        catch (FileNotFoundException) when (file.AtStart is not null)
        {
            // Gone between the look and the open.
            return new(file.RelativePath, false, ProtectedPathChange.Gone, null);
        }
        catch (UnauthorizedAccessException error)
        {
            return new(file.RelativePath, false, ProtectedPathChange.NotChecked, Out.DescribePermissionDenied(error));
        }
        catch (IOException error)
        {
            return new(file.RelativePath, false, ProtectedPathChange.NotChecked, Out.Field(error.Message));
        }
    }

    /// <summary>Looks at what's at <paramref name="relativePath"/> in the project, never through a symlink.</summary>
    /// <returns>What's there, or null where nothing is.</returns>
    /// <exception cref="IOException">It can't be looked at, or a directory on the way isn't one any more.</exception>
    /// <exception cref="UnauthorizedAccessException">Permission is denied.</exception>
    private static FileStatus? Look(SafeFileHandle? root, string projectDir, string relativePath)
    {
        var path = Path.Combine(projectDir, relativePath);
        using var parent = Native.OpenParentBelowIfThere(root, projectDir, path);
        return parent is null ? null : StatIn(parent, Path.GetFileName(path));
    }

    /// <summary>Gets what's at <paramref name="name"/> in <paramref name="parent"/>, never through a symlink.</summary>
    /// <returns>What's there, or null where nothing is.</returns>
    /// <exception cref="IOException">It can't be looked at.</exception>
    private static FileStatus? StatIn(SafeFileHandle parent, string name)
    {
        var now = Native.StatIn(parent, name, out var missing);
        if (now is null && !missing)
            throw new IOException("it can't be looked at");
        return now;
    }

    /// <summary>Tells whether <paramref name="now"/> is the file or directory the start found: the same device and
    /// inode, and but on macOS the same birth time.</summary>
    /// <remarks>
    /// As the end's checks tell the directories they pinned (<see cref="PinnedDir.IsSameRoot(FileStatus)"/>): ext4
    /// gives a file or directory made right after another is removed the removed one's inode, which its birth time
    /// tells apart, and nothing on Linux sets a birth time; on macOS whoever can set its times can set its birth time
    /// back, through Docker's file sharing too, while APFS never gives a new file a removed one's inode number.
    /// </remarks>
    private static bool IsSame(ulong device, ulong inode, long? birthTime, FileStatus now, bool macOS) =>
        now.Device == device && now.Inode == inode && (macOS || now.BirthTime == birthTime);
}
