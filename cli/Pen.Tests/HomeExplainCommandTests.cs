using Pen.Homes;
using Pen.Tools;

namespace Pen.Tests;

/// <summary>
/// pen home --explain: shows the manifest, what the home changed or deleted, and a preview of the next refresh from
/// sources staged privately in the temp dir and removed afterwards, changing nothing in the home or the runtime dir;
/// with user config it can't use, the manifest alone. Paths are escaped, and no contents or hashes are shown. Replaces
/// the console and probes locks: runs alone, with the other lock tests.
/// </summary>
[Collection(nameof(LockAndProcessTests))]
public sealed class HomeExplainCommandTests : IDisposable
{
    private readonly HomeRepo _repo = new();

    public void Dispose() => _repo.Dispose();

    private (int Code, string Stdout, string Stderr) Explain(HostEnv? host = null, Action<string>? staged = null) =>
        HomeRepo.Capture(() =>
            new HomeExplainCommand(host ?? _repo.Host, _repo.Project, RecipeCatalog.Embedded) { Staged = staged }
                .Run());

    /// <summary>Runs pen home --explain, checking it changed nothing in the runtime dir, the home included, while it
    /// had the sources staged or once it was done, that it staged them in the temp dir, and that it left nothing there.
    /// </summary>
    private (int Code, string Stdout, string Stderr) ExplainChangingNothing()
    {
        var before = HomeRepo.Snapshot(_repo.RuntimeDir);
        string? staging = null;
        SortedDictionary<string, string>? whileStaged = null;
        var result = Explain(staged: path =>
        {
            staging = path;
            whileStaged = HomeRepo.Snapshot(_repo.RuntimeDir);
        });
        if (staging is not null)
        {
            Assert.StartsWith(_repo.TempDir + "/" + HomeExplainCommand.TempPrefix, staging);
            Assert.Equal(before, whileStaged);
        }
        Assert.Equal(before, HomeRepo.Snapshot(_repo.RuntimeDir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_repo.TempDir));
        return result;
    }

    [Fact]
    public void ItShowsWhatEachPathFollows_AndPreviewsTheNextRefresh_ChangingNothing()
    {
        _repo.WriteSeed(".bashrc", "v1\n");
        _repo.WriteSeed(".profile", "v1\n");
        _repo.WriteSeed("gone", "v1\n");
        _repo.Refresh();
        _repo.WriteSeed(".bashrc", "v2\n");
        _repo.WriteHome(".profile", "mine\n");
        File.Delete(Path.Combine(_repo.Host.SeedDir, "gone"));
        _repo.WriteSeed("new", "v1\n");

        var (code, stdout, stderr) = ExplainChangingNothing();

        Assert.Equal(0, code);
        Assert.Contains("SANDBOX HOME\n", stdout);
        Assert.Contains("MANAGED PATHS\n", stdout);
        Assert.Matches(@"\n  \.bashrc +follows the seed\n", stdout);
        Assert.Matches(@"\n  \.codex/ +follows Pen's defaults\n", stdout);
        Assert.Contains("NEXT REFRESH\n", stdout);
        Assert.Matches(@"\n  \.bashrc +replace Pen's copy with the one from the seed\n", stdout);
        Assert.Matches(@"\n  \.profile +keep it as the home's own: the home changed it\n", stdout);
        Assert.Matches(@"\n  gone +remove Pen's copy: no source has it any more\n", stdout);
        Assert.Matches(@"\n  new +install it from the seed\n", stdout);
        Assert.Contains("pen: the next session to start here refreshes the home", stderr);
        Assert.Equal("v1\n", _repo.ReadHome(".bashrc"));
        Assert.Null(_repo.ReadHome("new"));
    }

    /// <summary>Local overrides, remembered deletions and masked directories are named as such, with the source
    /// they came from.</summary>
    [Fact]
    public void ItNamesOverrides_Deletions_AndMaskedDirectories()
    {
        _repo.WriteSeed(".profile", "v1\n");
        _repo.WriteSeed("deleted", "v1\n");
        _repo.WriteSeed("skills/a/SKILL.md", "a\n");
        _repo.Refresh();
        _repo.WriteHome(".profile", "mine\n");
        File.Delete(Path.Combine(_repo.Home, "deleted"));
        Directory.Delete(Path.Combine(_repo.Home, "skills"), recursive: true);
        _repo.Refresh();

        var (_, stdout, _) = ExplainChangingNothing();

        Assert.Matches(@"\n  \.profile +changed in the home, kept until reset \(from the seed\)\n", stdout);
        Assert.Matches(@"\n  deleted +deleted in the home, kept deleted until reset \(from the seed\)\n", stdout);
        Assert.Matches(@"\n  skills/ +deleted in the home, which masks it and everything below it until reset", stdout);
        Assert.Matches(@"\n  skills/a/ +[^\n]*; below skills/, which masks it\n", stdout);
        Assert.Contains("Nothing to change", stdout);
    }

    /// <summary>With user config it can't use, it says why and shows the manifest without a preview, staging nothing.
    /// </summary>
    [Fact]
    public void WithBrokenUserConfig_ItShowsTheManifestAlone_AndSaysWhy()
    {
        _repo.WriteSeed(".bashrc", "v1\n");
        _repo.Refresh();
        _repo.WriteUserConfig("allow = [\n");

        var (code, stdout, stderr) = ExplainChangingNothing();

        Assert.Equal(0, code);
        Assert.Matches(@"\n  \.bashrc +follows the seed\n", stdout);
        Assert.DoesNotContain("NEXT REFRESH", stdout);
        Assert.Contains("pen: warning: not previewing the next refresh: ~/.config/pen/config.toml can't be used\n",
            stderr);
        Assert.Contains("hint: fix it: no session starts until then", stderr);
        Assert.DoesNotContain("next session to start", stderr);

        // With a session running, or one that hasn't ended, it says the refresh waits, but not what a start does.
        var session = _repo.OpenSession("12345678");
        string running;
        using (FileLock.TryTake(session.LockFile, exclusive: true))
            running = ExplainChangingNothing().Stderr;
        var open = ExplainChangingNothing().Stderr;

        Assert.Contains("pen: the refresh waits: a session of this repo is running", running);
        Assert.Contains("pen: the refresh waits: an earlier session of this repo hasn't ended", open);
        foreach (var said in new[] { running, open })
        {
            Assert.DoesNotContain("session to start", said);
            Assert.DoesNotContain("the next start", said);
        }
    }

    /// <summary>Names the agent or a source chose are escaped: they can't add a line, a column or a color.</summary>
    [Fact]
    public void NamesAreEscaped()
    {
        _repo.WriteSeed("red\e[31m\nline\tx", "v1\n");
        _repo.Refresh();
        _repo.WriteSeed("red\e[31m\nline\tx", "v2\n");

        var (_, stdout, stderr) = ExplainChangingNothing();

        Assert.Contains(@"red\x1b[31m\nline\tx", stdout);
        Assert.DoesNotContain("\e", stdout + stderr);
        Assert.DoesNotContain("\nline", stdout + stderr);
        Assert.DoesNotContain("\t", stdout + stderr);
    }

    /// <summary>It shows paths and states, never what's in a file or the fingerprints Pen keeps.</summary>
    [Fact]
    public void NoContentsOrHashesAreShown()
    {
        _repo.WriteSeed(".netrc-like", "token=SEEKRIT-1\n");
        _repo.Refresh();
        _repo.WriteHome(".netrc-like", "token=SEEKRIT-2\n");
        _repo.WriteSeed(".other", "token=SEEKRIT-3\n");
        var digests = _repo.Manifest.Entries.Select(entry => entry.Digest).OfType<string>().ToList();

        var (_, stdout, stderr) = ExplainChangingNothing();

        Assert.NotEmpty(digests);
        Assert.DoesNotContain("SEEKRIT", stdout + stderr);
        foreach (var digest in digests)
            Assert.DoesNotContain(digest, stdout + stderr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch("[0-9a-f]{32}", stdout + stderr);
    }

    /// <summary>A session running defers the refresh, and an earlier one that hasn't ended does too: it says which.
    /// </summary>
    [Fact]
    public void ItSaysWhenTheRefreshWaits()
    {
        _repo.Refresh();
        var session = _repo.OpenSession("12345678");

        string running;
        using (FileLock.TryTake(session.LockFile, exclusive: true))
            running = ExplainChangingNothing().Stderr;
        var open = ExplainChangingNothing().Stderr;

        Assert.Contains("pen: the refresh waits: a session of this repo is running, and sessions share the home as " +
            "it stands\n", running);
        Assert.Contains("pen: the refresh waits: an earlier session of this repo hasn't ended\n", open);
    }

    /// <summary>An interrupted refresh is reported and not recovered: the preview plans from what recovering it
    /// would commit.</summary>
    [Fact]
    public void AnInterruptedUpdate_IsReported_NotRecovered()
    {
        _repo.WriteSeed(".bashrc", "v1\n");
        _repo.Refresh();
        _repo.WriteSeed(".bashrc", "v2\n");
        var pending = Path.Combine(_repo.RuntimeDir, HomeRefresher.PendingName);
        using (var staging = new TempDir())
        {
            var seed = new StagedDir(HomeLayer.Seed, staging.Sub("seed")).File(".bashrc", "v2\n").Read();
            var layers = HomeDisk.AllLayers([seed]);
            Assert.True(PinnedHome.TryOpen(_repo.RuntimeDir, out var home, out _));
            using (home)
            {
                var sources = new HomeSources(layers.Select(layer => layer.Snapshot));
                var observed = HomeScanner.Observe(home, HomePlanner.ListIncomingPaths(_repo.Manifest, sources));
                var plan = new HomePlanner(_repo.Manifest, sources, observed).PlanRefresh();
                File.WriteAllBytes(pending, HomePendingRecord.For(plan).Format());
            }
        }

        var (code, stdout, stderr) = ExplainChangingNothing();

        Assert.Equal(0, code);
        Assert.True(File.Exists(pending));
        Assert.Matches(@"\n  \.bashrc +replace Pen's copy with the one from the seed\n", stdout);
        Assert.Contains("pen: an update of the sandbox home was interrupted: the next refresh finishes recording it " +
            "first", stderr);
    }

    /// <summary>With [home].inherit selecting files, it cautions that they can hold secrets.</summary>
    [Fact]
    public void SelectedPersonalFiles_BringTheSecretsCaution()
    {
        File.WriteAllText(Path.Combine(_repo.Host.Home, ".bash_aliases"), "alias l=ls\n");
        _repo.WriteUserConfig("[home]\ninherit = [\".bash_aliases\"]\n");

        var (_, stdout, stderr) = ExplainChangingNothing();

        Assert.Matches(@"\n  \.bash_aliases +install it from your home\n", stdout);
        Assert.Contains("pen: warning: [home].inherit copies files from your home into every repo's sandbox home",
            stderr);
        _repo.WriteUserConfig("");
        Assert.DoesNotContain("[home].inherit copies", ExplainChangingNothing().Stderr);
    }

    /// <summary>A home no session has made yet is only named: nothing is created.</summary>
    [Fact]
    public void AHomeNotMadeYet_IsNamed_AndNothingIsCreated()
    {
        Directory.Delete(_repo.Home);

        var (code, stdout, stderr) = ExplainChangingNothing();

        Assert.Equal(0, code);
        Assert.Contains("SANDBOX HOME\n", stdout);
        Assert.Contains("doesn't exist yet: a session here creates it", stderr);
        Assert.False(Directory.Exists(_repo.Home));
    }

    /// <summary>The sources are staged in the temp dir, never the runtime dir, even where the run stops while they're
    /// staged.</summary>
    [Fact]
    public void TheSourcesAreStagedInTheTempDir()
    {
        _repo.WriteSeed(".bashrc", "v1\n");
        string? staging = null;
        string[]? inRuntimeDir = null;
        var seedStaged = false;

        var (code, _, _) = Explain(staged: path =>
        {
            staging = path;
            seedStaged = File.Exists(Path.Combine(path, "seed", ".bashrc"));
            inRuntimeDir = Directory.GetFileSystemEntries(_repo.RuntimeDir, HomeAdmission.StagingPrefix + "*");
        });

        Assert.Equal(0, code);
        Assert.NotNull(staging);
        Assert.StartsWith(_repo.TempDir + "/" + HomeExplainCommand.TempPrefix, staging);
        Assert.True(seedStaged);
        Assert.Empty(inRuntimeDir!);
        Assert.False(Directory.Exists(staging));
    }

    /// <summary>What a killed run left in the temp dir (its lock free) is removed by the next run; another run's
    /// directory, whose lock is held, one without a lock file, and a symlink are left.</summary>
    [Fact]
    public void ItRemovesWhatAKilledRunLeft_ButNotARunUnderWay()
    {
        var left = Path.Combine(_repo.TempDir, HomeExplainCommand.TempPrefix + "000000000001");
        var inherited = Path.Combine(left, HomeAdmission.StagingPrefix + "000000000002", "inherited");
        Directory.CreateDirectory(inherited);
        File.WriteAllText(Path.Combine(inherited, ".netrc"), "secret\n");
        File.WriteAllText(Path.Combine(left, HomeExplainCommand.LockName), "");
        var underWay = Path.Combine(_repo.TempDir, HomeExplainCommand.TempPrefix + "000000000003");
        Directory.CreateDirectory(Path.Combine(underWay, HomeAdmission.StagingPrefix + "000000000004"));
        var unlocked = Path.Combine(_repo.TempDir, HomeExplainCommand.TempPrefix + "000000000005");
        Directory.CreateDirectory(unlocked);
        using var target = new TempDir();
        File.WriteAllText(Path.Combine(target.Path, HomeExplainCommand.LockName), "");
        File.WriteAllText(Path.Combine(target.Path, "kept"), "");
        var link = Path.Combine(_repo.TempDir, HomeExplainCommand.TempPrefix + "000000000006");
        File.CreateSymbolicLink(link, target.Path);

        (int Code, string Stdout, string Stderr) result;
        using (FileLock.TryTake(Path.Combine(underWay, HomeExplainCommand.LockName), exclusive: true))
            result = Explain();

        Assert.Equal(0, result.Code);
        Assert.DoesNotContain("couldn't remove", result.Stderr);
        Assert.False(Directory.Exists(left));
        Assert.True(Directory.Exists(Path.Combine(underWay, HomeAdmission.StagingPrefix + "000000000004")));
        Assert.True(Directory.Exists(unlocked));
        Assert.True(File.Exists(Path.Combine(target.Path, "kept")));
        Assert.NotNull(new FileInfo(link).LinkTarget);
        Assert.Equal(3, Directory.GetFileSystemEntries(_repo.TempDir).Length);
    }

    /// <summary>TMPDIR is normalized, so what's staged under one written with // or /./ is removed.</summary>
    [Theory]
    [InlineData("//", "")]
    [InlineData("/./", "/")]
    public void ANonNormalTempDir_LeavesNothingBehind(string inserted, string trailing)
    {
        _repo.WriteSeed(".bashrc", "v1\n");
        var spelled = $"{Path.GetDirectoryName(_repo.TempDir)}{inserted}{Path.GetFileName(_repo.TempDir)}{trailing}";
        var host = _repo.Host with { Variables = new Dictionary<string, string> { ["TMPDIR"] = spelled } };
        Assert.Equal(_repo.TempDir, host.TempDir);

        var (code, _, stderr) = Explain(host);

        Assert.Equal(0, code);
        Assert.DoesNotContain("couldn't remove", stderr);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_repo.TempDir));
    }
}
