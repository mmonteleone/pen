using Pen.Masking;
using Pen.Shared.Control;

namespace Pen.Tests;

/// <summary>The session end's report of the paths it protected: each protected path that isn't what it was and each
/// protected file that was made, found through the pinned project dir without following a symlink; each path
/// pen-proxy's record says lost its protection; and that it can't tell which did, never that none did, where the record
/// can't be trusted.</summary>
public sealed class ProtectReportTests : IDisposable
{
    /// <summary>When the proxy's container last started, by Docker's clock, as docker inspect gives it.</summary>
    private const string LastStart = "2026-12-18T10:00:00.123456789Z";

    private static readonly DateTimeOffset AfterLastStart = new(2026, 12, 18, 10, 0, 1, TimeSpan.Zero);

    private static readonly ProtectMountIdentity Mount = new(1041, 41, "0:40", 7, null);

    private readonly TempDir _t = new();
    private readonly string _project;
    private readonly SessionDir _session;

    public ProtectReportTests()
    {
        _project = _t.Sub("project");
        _session = new SessionDir("pen-test-12345678", _t.Sub("runtime", "sessions", "12345678"));
        Directory.CreateDirectory(_session.EventsDir);
        _session.WriteTrustedRoots([Pin(_project)]);
    }

    public void Dispose() => _t.Dispose();

    [Fact]
    public void AFileThatsAsItWas_AndOneStillMissing_AreNotReported()
    {
        Protect(Existing(".envrc", "export A=1"), Missing(".mcp.json"));

        Assert.Empty(Warnings());
    }

    [Fact]
    public void AFileMissingAtTheStart_ThatsThereNow_IsReportedAsCreated()
    {
        Protect(Missing(".mcp.json"), Missing(".claude/settings.json"));
        File.WriteAllText(Path.Combine(_project, ".mcp.json"), "{}");

        Assert.Equal(
            ["the session created .mcp.json, which you protect; review it before your tools use it"], Warnings());
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("symlink")]
    public void AnythingAtAMissingFilesPath_IsReportedAsCreated(string what)
    {
        Protect(Missing(".mcp.json"));
        var path = Path.Combine(_project, ".mcp.json");
        if (what == "directory")
            Directory.CreateDirectory(path);
        else
            File.CreateSymbolicLink(path, "/nonexistent");

        Assert.Equal([ProtectedPathChange.Created], Report().Paths.Select(file => file.Change));
    }

    [Theory]
    [InlineData("content", "changed")]
    [InlineData("inode", "replaced")]
    [InlineData("gone", "gone")]
    [InlineData("directory", "replaced")]
    [InlineData("symlink", "replaced")]
    public void AFileThatChanged_IsReported_AsChangedOnlyWhereItsTheSameFile(string how, string change)
    {
        Protect(Existing(".envrc", "export A=1"));
        var envrc = Path.Combine(_project, ".envrc");
        switch (how)
        {
            case "content":
                File.WriteAllText(envrc, "export A=2");
                break;
            case "inode":
                // The same bytes in another file, as an editor's save through a rename leaves it.
                File.WriteAllText(envrc + ".new", "export A=1");
                File.Move(envrc + ".new", envrc, overwrite: true);
                break;
            case "gone":
                File.Delete(envrc);
                break;
            case "directory":
                File.Delete(envrc);
                Directory.CreateDirectory(envrc);
                break;
            default:
                // A symlink to a file holding the same: never followed.
                var same = _t.Sub("elsewhere");
                File.WriteAllText(Path.Combine(same, "envrc"), "export A=1");
                File.Delete(envrc);
                File.CreateSymbolicLink(envrc, Path.Combine(same, "envrc"));
                break;
        }

        Assert.Equal([(".envrc", false, Enum.Parse<ProtectedPathChange>(change, ignoreCase: true))],
            Report().Paths.Select(path => (path.RelativePath, path.IsDirectory, path.Change)));
    }

    /// <summary>A file that's the one it was, holding something else, was written through another name for it, which
    /// its mount doesn't cover, or in place on the host: the line doesn't let the user take it for their own edit
    /// alone. Any other file there now is a loss of its mount, worded as one.</summary>
    [Fact]
    public void AChangedFile_AndAReplacedOne_AreWordedApart()
    {
        Protect(Existing(".envrc", "export A=1"), Existing("a.json", "{}"), Existing("b.json", "{}"));
        File.WriteAllText(Path.Combine(_project, ".envrc"), "export A=2");
        File.WriteAllText(Path.Combine(_project, "a.json.new"), "{}");
        File.Move(Path.Combine(_project, "a.json.new"), Path.Combine(_project, "a.json"), overwrite: true);
        File.Delete(Path.Combine(_project, "b.json"));

        Assert.Equal(
            [
                ".envrc, which you protect, changed during the session, and the agent can write it through another " +
                    "name for it (another spelling, or a hard link); review it, even if you changed it yourself",
                "a.json, which you protect, was replaced during the session (on the host or through another " +
                    "spelling), and the agent may have changed it until the session ended; review it",
                "b.json, which you protect, was removed or renamed during the session (on the host or through " +
                    "another spelling), and the agent may have changed it, or what took its place, until the session " +
                    "ended; review it",
            ],
            Warnings());
    }

    [Fact]
    public void ALargeFile_IsComparedBySizeAndModificationTime()
    {
        var path = Path.Combine(_project, "big.bin");
        using (var stream = File.Create(path))
            stream.SetLength(ProtectedFileState.LargeFile + 1);
        Protect(Existing("big.bin"));
        Assert.StartsWith("size:", ReadState("big.bin").Content, StringComparison.Ordinal);
        Assert.Empty(Warnings());

        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(-5));

        Assert.Equal([ProtectedPathChange.Changed], Report().Paths.Select(file => file.Change));
    }

    /// <summary>Another session's agent can move a directory inside its own project and put a symlink in its place:
    /// the report never follows it, to a file that would pass or one that would be taken for made.</summary>
    [Fact]
    public void ADirectorySwappedForASymlink_IsntFollowed()
    {
        Protect(Existing(".claude/settings.json", "{}"), Missing(".claude/new.json"));
        var claude = Path.Combine(_project, ".claude");
        var elsewhere = _t.Sub("elsewhere");
        File.Copy(Path.Combine(claude, "settings.json"), Path.Combine(elsewhere, "settings.json"));
        File.WriteAllText(Path.Combine(elsewhere, "new.json"), "{}");
        Directory.Move(claude, _t.Path + "/moved");
        Directory.CreateSymbolicLink(claude, elsewhere);

        var files = Report().Paths;

        Assert.Equal(
            [
                (".claude/new.json", ProtectedPathChange.NotChecked),
                (".claude/settings.json", ProtectedPathChange.NotChecked),
            ],
            files.Select(file => (file.RelativePath, file.Change)));
        Assert.All(files, file => Assert.Contains("isn't a directory any more", file.Reason, StringComparison.Ordinal));
    }

    [Fact]
    public void AFileWhoseDirectoryIsGone_IsGone_AndAMissingOneThereIsStillMissing()
    {
        Protect(Existing(".claude/settings.json", "{}"), Missing(".vscode/mcp.json"));
        Directory.Delete(Path.Combine(_project, ".claude"), recursive: true);

        Assert.Equal(
            [(".claude/settings.json", ProtectedPathChange.Gone)],
            Report().Paths.Select(file => (file.RelativePath, file.Change)));
    }

    [Fact]
    public void AProjectDirThatIsntThePinnedOne_LeavesTheFilesUnchecked()
    {
        Protect(Existing(".envrc", "export A=1"));
        Directory.Move(_project, _t.Path + "/moved");
        Directory.CreateDirectory(_project);
        File.WriteAllText(Path.Combine(_project, ".envrc"), "export A=1");

        var report = Report();

        Assert.Empty(report.Paths);
        Assert.Equal(
            $"couldn't check the paths you protect for changes: {_project} isn't the directory the session started " +
                "in any more; review them",
            Assert.Single(GitCheckWording.ProtectWarnings(report)));
    }

    [Theory]
    [InlineData("replaced",
        ".vscode/, which you protect, was replaced on the host during the session, and the agent may have changed " +
            "it until the session ended; review it")]
    [InlineData("removed",
        ".vscode/, which you protect, was removed or renamed on the host during the session, and the agent may have " +
            "changed it, or what took its place, until the session ended; review it")]
    [InlineData("unprotectable",
        ".vscode/, which you protect, became something Pen won't protect during the session (a symlink, say), so " +
            "the agent may have changed it until the session ended; review it")]
    [InlineData("unverified",
        "couldn't confirm that .vscode/, which you protect, stayed protected while the session's proxy restarted, so " +
            "the agent may have changed it; review it")]
    public void EachLostPath_IsReportedByHowItLostItsProtection(string how, string line)
    {
        Protect(Existing(".envrc", "x"));
        ProtectPaths(".vscode", ".envrc");
        WriteRecord(Entry(".vscode", lost: Enum.Parse<ProtectLoss>(how, ignoreCase: true)), Entry(".envrc"));

        Assert.Equal([line], Warnings());
    }

    [Fact]
    public void ALostFile_HasNoTrailingSlash_AndIsntSaidToHaveChangedToo()
    {
        Protect(Existing(".envrc", "x"));
        ProtectPaths(".envrc");
        WriteRecord(Entry(".envrc", lost: ProtectLoss.Replaced));
        File.WriteAllText(Path.Combine(_project, ".envrc"), "y");

        Assert.Equal(
            [".envrc, which you protect, was replaced on the host during the session, and the agent may have " +
                "changed it until the session ended; review it"],
            Warnings());
    }

    [Fact]
    public void ADirectoryThatsTheOneItWas_IsntReported()
    {
        ProtectDirs(Dir(".vscode"));
        File.WriteAllText(Path.Combine(_project, ".vscode", "tasks.json"), "{}");

        Assert.Empty(Warnings());
    }

    /// <summary>pen-proxy's record is only as new as its last look: a directory the host replaced after it, which took
    /// its mount away, isn't in it, but is another directory at the end.</summary>
    [Theory]
    [InlineData("replaced", ".vscode/, which you protect, was replaced during the session (on the host or through " +
        "another spelling), and the agent may have changed it until the session ended; review it")]
    [InlineData("file", ".vscode/, which you protect, was replaced during the session (on the host or through " +
        "another spelling), and the agent may have changed it until the session ended; review it")]
    [InlineData("gone", ".vscode/, which you protect, was removed or renamed during the session (on the host or " +
        "through another spelling), and the agent may have changed it, or what took its place, until the session " +
        "ended; review it")]
    public void ADirectoryReplacedWithNoLossRecorded_IsReportedAsALoss(string how, string line)
    {
        ProtectDirs(Dir(".vscode"));
        var vscode = Path.Combine(_project, ".vscode");
        // Kept, so the new one can't have its inode.
        Directory.Move(vscode, Path.Combine(_t.Path, "old-vscode"));
        if (how == "replaced")
            Directory.CreateDirectory(vscode);
        else if (how == "file")
            File.WriteAllText(vscode, "");

        Assert.Equal([line], Warnings());
    }

    [Fact]
    public void ADirectoryWhoseLossIsRecorded_IsNamedOnce()
    {
        ProtectDirs(Dir(".vscode"));
        WriteRecord(Entry(".vscode", lost: ProtectLoss.Replaced));
        Directory.Move(Path.Combine(_project, ".vscode"), Path.Combine(_t.Path, "old-vscode"));
        Directory.CreateDirectory(Path.Combine(_project, ".vscode"));

        Assert.Equal(
            [".vscode/, which you protect, was replaced on the host during the session, and the agent may have " +
                "changed it until the session ended; review it"],
            Warnings());
    }

    /// <summary>Before Linux 6.8 a restart of pen-proxy can't tell the mounts it finds from ones made again, so the
    /// agent can make every path still mounted unverified: what the end knows of such a path is named instead.
    /// </summary>
    [Fact]
    public void AnUnverifiedDirectory_ThatWasReplaced_IsNamedAsReplaced()
    {
        ProtectDirs(Dir(".vscode"));
        WriteRecord(Entry(".vscode", lost: ProtectLoss.Unverified));
        Directory.Move(Path.Combine(_project, ".vscode"), Path.Combine(_t.Path, "old-vscode"));
        Directory.CreateDirectory(Path.Combine(_project, ".vscode"));

        Assert.Equal(
            [".vscode/, which you protect, was replaced during the session (on the host or through another " +
                "spelling), and the agent may have changed it until the session ended; review it"],
            Warnings());
    }

    [Fact]
    public void AnUnverifiedFile_ThatChanged_IsNamedAsChanged()
    {
        Protect(Existing(".envrc", "export A=1"));
        WriteRecord(Entry(".envrc", lost: ProtectLoss.Unverified));
        File.WriteAllText(Path.Combine(_project, ".envrc"), "export A=2");

        Assert.Equal(
            [".envrc, which you protect, changed during the session, and the agent can write it through another " +
                "name for it (another spelling, or a hard link); review it, even if you changed it yourself"],
            Warnings());
    }

    [Fact]
    public void AnUnverifiedPath_ThatsGone_IsNamedAsGone()
    {
        Protect(Existing(".envrc", "export A=1"));
        WriteRecord(Entry(".envrc", lost: ProtectLoss.Unverified));
        File.Delete(Path.Combine(_project, ".envrc"));

        Assert.Equal(
            [".envrc, which you protect, was removed or renamed during the session (on the host or through another " +
                "spelling), and the agent may have changed it, or what took its place, until the session ended; " +
                "review it"],
            Warnings());
    }

    [Fact]
    public void AnUnverifiedPath_ThatsAsItWas_IsNamedAsUnverified()
    {
        Protect(Existing(".envrc", "export A=1"));
        WriteRecord(Entry(".envrc", lost: ProtectLoss.Unverified));

        Assert.Equal(
            ["couldn't confirm that .envrc, which you protect, stayed protected while the session's proxy restarted, " +
                "so the agent may have changed it; review it"],
            Warnings());
    }

    /// <summary>A path that lost its protection and couldn't be looked at is named by its loss alone.</summary>
    [Theory]
    [InlineData("replaced",
        ".claude/settings.json, which you protect, was replaced on the host during the session, and the agent may " +
            "have changed it until the session ended; review it")]
    [InlineData("unverified",
        "couldn't confirm that .claude/settings.json, which you protect, stayed protected while the session's proxy " +
            "restarted, so the agent may have changed it; review it")]
    public void ALostPathThatCouldntBeLookedAt_IsNamedOnce(string how, string line)
    {
        Protect(Existing(".claude/settings.json", "{}"));
        WriteRecord(Entry(".claude/settings.json", lost: Enum.Parse<ProtectLoss>(how, ignoreCase: true)));
        var elsewhere = _t.Sub("elsewhere");
        Directory.Move(Path.Combine(_project, ".claude"), _t.Path + "/moved");
        Directory.CreateSymbolicLink(Path.Combine(_project, ".claude"), elsewhere);

        Assert.Equal([ProtectedPathChange.NotChecked], Report().Paths.Select(file => file.Change));
        Assert.Equal([line], Warnings());
    }

    /// <summary>Birth times tell a directory from one made in its place with its inode on Linux, where nothing sets
    /// them; on macOS the agent can set one back through Docker's file sharing, and APFS never reuses an inode.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ABirthTimeTellsADirectoryApart_ButOnMacOS(bool macOS, bool reported)
    {
        var vscode = Dir(".vscode");
        ProtectDirs(vscode with { BirthTime = (vscode.BirthTime ?? 0) + 1 });

        var report = ProtectReport.Make(_session, _project, macOS) ?? throw new InvalidOperationException();

        Assert.Equal(reported ? [ProtectedPathChange.Replaced] : [], report.Paths.Select(path => path.Change));
    }

    /// <summary>What the start recorded says the session made paths read-only, so the proxy kept a record, even where
    /// proxy.json can't be read; a session with neither, as one an older Pen started, gets no report.</summary>
    [Theory]
    [InlineData("missing", true)]
    [InlineData("damaged", true)]
    [InlineData("missing", false)]
    [InlineData("damaged", false)]
    public void AProxyConfigThatCantBeRead_LeavesTheReportToWhatTheStartRecorded(string config, bool recorded)
    {
        if (recorded)
            ProtectDirs(Dir(".vscode"));
        File.Delete(RecordPath);
        Directory.CreateDirectory(_session.ProxyConfigDir);
        if (config == "damaged")
            File.WriteAllText(_session.ProxyConfigPath, "{");
        else
            File.Delete(_session.ProxyConfigPath);

        var report = ProtectReport.Make(_session, _project);

        if (!recorded)
        {
            Assert.Null(report);
            return;
        }
        Assert.Equal(
            ["couldn't tell which protected paths lost their protection during the session: the proxy left no record " +
                "of them, so the agent may have changed any of them; review what you protect"],
            GitCheckWording.ProtectWarnings(report!));
    }

    [Fact]
    public void ARecordWithNoLoss_ReportsNothing()
    {
        ProtectPaths(".vscode");
        WriteRecord(Entry(".vscode"));

        Assert.True(Report().IsEmpty);
    }

    [Theory]
    [InlineData("missing", "the proxy left no record of them")]
    [InlineData("unreadable", "the proxy's record of them can't be read")]
    [InlineData("damaged", "the proxy's record of them is damaged")]
    [InlineData("truncated", "the proxy's record of them is damaged")]
    [InlineData("incomplete", "the proxy found a loss it couldn't record")]
    [InlineData("never looked", "the proxy stopped before it first looked at them")]
    [InlineData("stale", "the proxy restarted after it last recorded them, and stopped before it looked again")]
    [InlineData("start unknown", "pen couldn't read when the proxy last started")]
    public void ARecordThatCantBeTrusted_SaysItCantTell_NeverNone(string why, string cause)
    {
        ProtectPaths(".vscode");
        var record = RecordPath;
        switch (why)
        {
            case "missing":
                break;
            case "unreadable":
                Directory.CreateDirectory(record);
                break;
            case "damaged":
                File.WriteAllText(record, "{}");
                break;
            case "truncated":
                File.WriteAllText(record, "");
                break;
            case "incomplete":
                WriteRecord(Entry(".vscode"));
                File.WriteAllText(Path.Combine(_session.EventsDir, ProtectRecord.IncompleteMarkerName), "");
                break;
            case "never looked":
                WriteRecord(Entry(".vscode", ProtectMountState.Unknown));
                break;
            case "stale":
                WriteRecord(AfterLastStart.AddSeconds(-2), Entry(".vscode"));
                break;
            default:
                WriteRecord(Entry(".vscode"));
                File.Delete(_session.ProxyLastStartFile);
                break;
        }

        Assert.Equal(
            [$"couldn't tell which protected paths lost their protection during the session: {cause}, so the agent " +
                "may have changed any of them; review what you protect"],
            Warnings());
    }

    [Fact]
    public void ARecordThatCantBeTrusted_StillListsWhatItSaysWasLost()
    {
        ProtectPaths(".vscode", ".idea");
        WriteRecord(Entry(".vscode", lost: ProtectLoss.Removed), Entry(".idea", ProtectMountState.Unknown));
        File.WriteAllText(Path.Combine(_session.EventsDir, ProtectRecord.IncompleteMarkerName), "");

        var warnings = Warnings();

        Assert.Equal(2, warnings.Count);
        Assert.StartsWith(".vscode/, which you protect, was removed", warnings[0], StringComparison.Ordinal);
        Assert.StartsWith("couldn't tell whether other protected paths lost their protection", warnings[1],
            StringComparison.Ordinal);
    }

    [Fact]
    public void ASessionAnOlderPenStarted_GetsNoReport()
    {
        // proxy.json without protect, no protected-files, and no record.
        ProxyTestFiles.WriteConfig(_session);

        Assert.Null(ProtectReport.Make(_session, _project));
    }

    [Fact]
    public void ASessionThatProtectsOnlyMissingFiles_ExpectsNoRecord()
    {
        Protect(Missing(".mcp.json"));
        ProxyTestFiles.WriteConfig(_session);

        Assert.Empty(Warnings());
    }

    [Fact]
    public void PathsAreEscaped()
    {
        ProtectPaths("evil\u001b[2J");
        WriteRecord(Entry("evil\u001b[2J", lost: ProtectLoss.Replaced));

        var line = Assert.Single(Warnings());

        Assert.DoesNotContain('\u001b', line);
        Assert.StartsWith(Out.Field("evil\u001b[2J") + "/,", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ManyPaths_AreCapped()
    {
        var names = Enumerable.Range(0, GitCheckWording.MaxProtectedListed + 3).Select(i => $"d{i}").ToArray();
        ProtectPaths(names);
        WriteRecord([.. names.Select(name => Entry(name, lost: ProtectLoss.Replaced))]);

        var warnings = Warnings();

        Assert.Equal(GitCheckWording.MaxProtectedListed + 1, warnings.Count);
        Assert.Equal(
            "… and 3 more paths you protect to review",
            warnings[^1]);
    }

    private string RecordPath => Path.Combine(_session.EventsDir, ProtectRecord.FileName);

    private ProtectReport Report() => ProtectReport.Make(_session, _project) ?? throw new InvalidOperationException();

    private IReadOnlyList<string> Warnings() => GitCheckWording.ProtectWarnings(Report());

    /// <summary>Writes protected-files for <paramref name="files"/>, as a session's start does, and proxy.json and a
    /// record that protect those that exist, each still protected.</summary>
    private void Protect(params ProtectedFileRecord[] files) => Protect(files, []);

    /// <summary>Writes protected-files for <paramref name="dirs"/>, as a session's start does, and proxy.json and a
    /// record that protect them, each still protected.</summary>
    private void ProtectDirs(params ProtectedDirRecord[] dirs) => Protect([], dirs);

    private void Protect(ProtectedFileRecord[] files, ProtectedDirRecord[] dirs)
    {
        _session.WriteProtectedPaths(new(files, dirs));
        string[] readOnly =
        [
            .. dirs.Select(dir => dir.RelativePath),
            .. files.Where(file => file.AtStart is not null).Select(file => file.RelativePath),
        ];
        if (readOnly.Length == 0)
            return;
        ProtectPaths(readOnly);
        WriteRecord([.. readOnly.Select(path => Entry(path))]);
    }

    /// <summary>Makes the directory <paramref name="relative"/> in the project, and records it as it is now.</summary>
    private ProtectedDirRecord Dir(string relative)
    {
        var path = Path.Combine(_project, relative);
        Directory.CreateDirectory(path);
        var found = Native.Stat(path, follow: false) ?? throw new InvalidOperationException("no stat");
        return new(relative, found.Device, found.Inode, found.BirthTime);
    }

    /// <summary>Makes <paramref name="relative"/> in the project, holding <paramref name="text"/> unless it's there,
    /// and records it as it is now.</summary>
    private ProtectedFileRecord Existing(string relative, string? text = null)
    {
        var path = Path.Combine(_project, relative);
        if (text is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        return new(relative, ReadState(relative));
    }

    private ProtectedFileState ReadState(string relative)
    {
        using var handle = File.OpenHandle(Path.Combine(_project, relative));
        return ProtectedFileState.Read(handle);
    }

    private static ProtectedFileRecord Missing(string relative) => new(relative, null);

    /// <summary>Writes proxy.json protecting <paramref name="relative"/>, each read-only, in a project outside a repo
    /// (no git dir for the watcher), and records when the proxy last started.</summary>
    private void ProtectPaths(params string[] relative)
    {
        Directory.CreateDirectory(_session.ProxyConfigDir);
        _session.WriteProxyConfig(ProxyConfigFile.ForSession(
            SessionFiles.ProxyEventsDir, new([], open: false, deny: [], toolDomains: []), 1, new(_project, null, []),
            null,
            new([.. relative.Select(path => new ProxyConfigFile.ProtectedPathSettings(
                Path.Combine(_project, path), ProxyConfigFile.ReadOnlyKind))])));
        _session.WriteProxyLastStart(LastStart);
    }

    private void WriteRecord(params ProtectRecordEntry[] entries) => WriteRecord(AfterLastStart, entries);

    private void WriteRecord(DateTimeOffset runStarted, params ProtectRecordEntry[] entries) =>
        File.WriteAllBytes(RecordPath, new ProtectRecord(_project, runStarted, entries).Format());

    private static ProtectRecordEntry Entry(
        string path, ProtectMountState state = ProtectMountState.Protected, ProtectLoss? lost = null) =>
        new(path, true, state, state is ProtectMountState.Protected ? Mount : null, lost);

    private static PinnedDir Pin(string dir)
    {
        var found = Native.Stat(dir, follow: false) ?? throw new InvalidOperationException("no stat");
        return new(dir, "", found.Device, found.Inode, found.BirthTime);
    }
}
