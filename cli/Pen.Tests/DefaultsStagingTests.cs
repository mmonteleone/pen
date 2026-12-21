using System.Diagnostics;
using System.Text;
using Pen.Homes;

namespace Pen.Tests;

/// <summary>
/// DefaultsStaging stages the defaults layer: Pen's embedded agent files in every repo, and the Git identity from
/// ~/.config/pen/defaults/.gitconfig, which is absent only where it's confirmed missing and unknown otherwise.
/// </summary>
public class DefaultsStagingTests
{
    private static readonly string[] AgentFiles =
        [".claude/CLAUDE.md", ".claude/settings.json", ".codex/AGENTS.md", ".codex/config.toml"];

    private sealed class Setup : IDisposable
    {
        private readonly TempDir _temp = new();

        public Setup()
        {
            Host = _temp.Host();
            Directory.CreateDirectory(Host.ConfigDir);
        }

        public HostEnv Host { get; }

        public string Staged => Path.Combine(_temp.Path, "staged");

        public string GitConfig => Path.Combine(Host.DefaultsDir, ".gitconfig");

        public string Outside => _temp.Sub("outside");

        public void WriteGitConfig(string text)
        {
            Directory.CreateDirectory(Host.DefaultsDir);
            File.WriteAllText(GitConfig, text);
        }

        public StagedLayer Stage() => DefaultsStaging.Stage(Host, Staged);

        public void Dispose()
        {
            foreach (var dir in new[] { Host.DefaultsDir, Host.ConfigDir })
            {
                if (Directory.Exists(dir) && !PathChecks.IsLink(dir))
                    File.SetUnixFileMode(dir, (UnixFileMode)0b111_000_000);
            }
            _temp.Dispose();
        }
    }

    /// <summary>Fails instead of hanging the suite if staging blocks (opening a FIFO, say).</summary>
    private static T Within10s<T>(Func<T> f)
    {
        var task = Task.Factory.StartNew(f, TaskCreationOptions.LongRunning);
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "staging blocked or didn't end");
        return task.Result;
    }

    private static FileFingerprint Fingerprint(string text, bool executable = false) =>
        FileFingerprint.Of(Encoding.UTF8.GetBytes(text), executable);

    [Fact]
    public void TheEmbeddedAgentFiles_AreStagedAsTheyAre_WithoutAnyHostFile()
    {
        using var setup = new Setup();
        var layer = setup.Stage();

        Assert.Equal(HomeLayer.Defaults, layer.Layer);
        Assert.Equal(AgentFiles, layer.Snapshot.Files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal([".claude", ".codex"], layer.Snapshot.Directories.Order(StringComparer.Ordinal));
        Assert.Empty(layer.Snapshot.Unknown);
        foreach (var path in AgentFiles)
        {
            Assert.Equal(FileFingerprint.Of(Embedded.ReadBytes(HomeDefaults.FilesPrefix + path), executable: false),
                layer.Snapshot.Files[path]);
        }
    }

    [Fact]
    public void TheSameFilesAreStagedForEveryRepo_WhateverTheUsersConfig()
    {
        using var first = new Setup();
        using var second = new Setup();
        File.WriteAllText(second.Host.UserConfigPath, "tools = []\n");
        Assert.Equal(first.Stage().Snapshot.Files, second.Stage().Snapshot.Files);
    }

    [Fact]
    public void TheDefaultsGitConfig_IsStagedWithItsExecutableBit()
    {
        using var setup = new Setup();
        setup.WriteGitConfig("[user]\n\tname = \"N\"\n");
        var layer = setup.Stage();
        Assert.Equal(Fingerprint("[user]\n\tname = \"N\"\n"), layer.Snapshot.Files[".gitconfig"]);

        using var executable = new Setup();
        executable.WriteGitConfig("x");
        File.SetUnixFileMode(executable.GitConfig, (UnixFileMode)0b111_100_100);
        Assert.Equal(Fingerprint("x", executable: true), executable.Stage().Snapshot.Files[".gitconfig"]);
    }

    [Fact]
    public void TheRenderedIdentity_IsWhatsStaged()
    {
        using var setup = new Setup();
        UserConfigInitializer.EnsureExists(setup.Host, () => new GitIdentity("N", "n@example.invalid"));
        var layer = setup.Stage();
        Assert.Equal(Fingerprint(File.ReadAllText(setup.GitConfig)), layer.Snapshot.Files[".gitconfig"]);
        Assert.Contains("\tname = \"N\"", File.ReadAllText(Path.Combine(setup.Staged, ".gitconfig")));
    }

    [Fact]
    public void AMissingDefaultsDir_OrGitConfig_IsAbsence()
    {
        using var noDir = new Setup();
        var withoutDir = noDir.Stage();
        Assert.False(withoutDir.Snapshot.Files.ContainsKey(".gitconfig"));
        Assert.Empty(withoutDir.Snapshot.Unknown);

        using var noFile = new Setup();
        Directory.CreateDirectory(noFile.Host.DefaultsDir);
        var layer = noFile.Stage();
        Assert.False(layer.Snapshot.Files.ContainsKey(".gitconfig"));
        Assert.Empty(layer.Snapshot.Unknown);
    }

    [Fact]
    public void AMissingConfigDir_IsAbsence()
    {
        using var setup = new Setup();
        Directory.Delete(setup.Host.ConfigDir);
        var layer = setup.Stage();
        Assert.Empty(layer.Snapshot.Unknown);
        Assert.Equal(AgentFiles, layer.Snapshot.Files.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ASymlinkAtTheGitConfig_IsUnknown_AndNotFollowed()
    {
        using var setup = new Setup();
        var target = Path.Combine(setup.Outside, "gitconfig");
        File.WriteAllText(target, "elsewhere");
        Directory.CreateDirectory(setup.Host.DefaultsDir);
        File.CreateSymbolicLink(setup.GitConfig, target);

        var layer = setup.Stage();
        Assert.Equal(SourceProblem.UnsafeLink, layer.Snapshot.Unknown[".gitconfig"]);
        Assert.False(layer.Snapshot.Files.ContainsKey(".gitconfig"));
        Assert.False(File.Exists(Path.Combine(setup.Staged, ".gitconfig")));
        // The rest of the layer is still staged.
        Assert.Equal(AgentFiles, layer.Snapshot.Files.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ASymlinkAtTheDefaultsDir_IsUnknown_AndNotFollowed()
    {
        using var setup = new Setup();
        var target = setup.Outside;
        File.WriteAllText(Path.Combine(target, ".gitconfig"), "elsewhere");
        Directory.CreateSymbolicLink(setup.Host.DefaultsDir, target);

        Assert.Equal(SourceProblem.UnsafeLink, setup.Stage().Snapshot.Unknown[".gitconfig"]);
    }

    [Fact]
    public void ADanglingSymlink_IsUnknown_NotAbsence()
    {
        using var setup = new Setup();
        Directory.CreateDirectory(setup.Host.DefaultsDir);
        File.CreateSymbolicLink(setup.GitConfig, Path.Combine(setup.Outside, "missing"));
        Assert.Equal(SourceProblem.UnsafeLink, setup.Stage().Snapshot.Unknown[".gitconfig"]);
    }

    [Fact]
    public void AGitConfigThatIsntARegularFile_OrADefaultsThatIsntADirectory_IsUnknown()
    {
        using var directory = new Setup();
        Directory.CreateDirectory(directory.GitConfig);
        Assert.Equal(SourceProblem.Unreadable, directory.Stage().Snapshot.Unknown[".gitconfig"]);

        using var file = new Setup();
        File.WriteAllText(file.Host.DefaultsDir, "not a dir");
        Assert.Equal(SourceProblem.Unreadable, file.Stage().Snapshot.Unknown[".gitconfig"]);
    }

    [Fact]
    public void AFifoAtTheGitConfig_IsUnknown_AndStagingDoesntBlock()
    {
        using var setup = new Setup();
        Directory.CreateDirectory(setup.Host.DefaultsDir);
        var r = Process.RunAndCaptureText(new ProcessStartInfo("mkfifo", [setup.GitConfig])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        Assert.Equal(0, r.ExitStatus.ExitCode);

        var layer = Within10s(setup.Stage);
        Assert.Equal(SourceProblem.Unreadable, layer.Snapshot.Unknown[".gitconfig"]);
        Assert.False(layer.Snapshot.Files.ContainsKey(".gitconfig"));
        Assert.Equal(AgentFiles, layer.Snapshot.Files.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AConfigDirOpenedButNotSearchable_IsUnknown_NotAbsence()
    {
        // Linux opens a directory to reach what's in it (O_PATH) without any permission and checks search permission
        // at each lookup; macOS checks it at the open (O_SEARCH) alone, which AnUnsearchableDefaultsDir_OrConfigDir
        // covers.
        Assert.SkipUnless(OperatingSystem.IsLinux(), "macOS checks search permission when it opens the directory");
        Assert.SkipWhen(Native.GetUid() == 0, "root searches any directory");
        using var setup = new Setup();
        setup.WriteGitConfig("x");
        File.SetUnixFileMode(setup.Host.ConfigDir, UnixFileMode.None);
        using (var opened = Native.OpenDirectoryToSearch(setup.Host.ConfigDir))
            Assert.NotNull(opened);

        var layer = setup.Stage();
        Assert.Equal(SourceProblem.Unreadable, layer.Snapshot.Unknown[".gitconfig"]);
        Assert.False(layer.Snapshot.Files.ContainsKey(".gitconfig"));
    }

    [Fact]
    public void AnUnreadableGitConfig_IsUnknown_NotAbsence()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root reads any file");
        using var setup = new Setup();
        setup.WriteGitConfig("secret");
        File.SetUnixFileMode(setup.GitConfig, UnixFileMode.None);

        var layer = setup.Stage();
        Assert.Equal(SourceProblem.Unreadable, layer.Snapshot.Unknown[".gitconfig"]);
        Assert.False(layer.Snapshot.Files.ContainsKey(".gitconfig"));
    }

    [Fact]
    public void AnUnsearchableDefaultsDir_OrConfigDir_IsUnknown_NotAbsence()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root searches any directory");
        using var defaults = new Setup();
        defaults.WriteGitConfig("x");
        File.SetUnixFileMode(defaults.Host.DefaultsDir, UnixFileMode.None);
        Assert.Equal(SourceProblem.Unreadable, defaults.Stage().Snapshot.Unknown[".gitconfig"]);

        using var config = new Setup();
        config.WriteGitConfig("x");
        File.SetUnixFileMode(config.Host.ConfigDir, UnixFileMode.None);
        Assert.Equal(SourceProblem.Unreadable, config.Stage().Snapshot.Unknown[".gitconfig"]);
    }

    [Fact]
    public void AGitConfigOverTheLimit_IsUnknown()
    {
        using var setup = new Setup();
        setup.WriteGitConfig(new string('#', DefaultsStaging.MaxGitConfigBytes + 1));
        Assert.Equal(SourceProblem.StagingLimit, setup.Stage().Snapshot.Unknown[".gitconfig"]);
    }

    [Fact]
    public void TheStagedDirIsPrivate_AndMustBeNew()
    {
        using var setup = new Setup();
        setup.WriteGitConfig("x");
        setup.Stage();
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(setup.Staged));
        Assert.Equal(UnixFileMode.None,
            File.GetUnixFileMode(Path.Combine(setup.Staged, ".gitconfig")) & (UnixFileMode)0b000_111_111);
        Assert.Throws<IOException>(() => setup.Stage());
    }

    [Fact]
    public void ADirectoryOrASymlinkAtTheDestination_IsRefused_AndLeftAsItIs()
    {
        using var setup = new Setup();
        Directory.CreateDirectory(setup.Staged);
        Assert.Throws<IOException>(() => setup.Stage());
        Assert.Empty(Directory.EnumerateFileSystemEntries(setup.Staged));

        using var linked = new Setup();
        Directory.CreateSymbolicLink(linked.Staged, linked.Outside);
        Assert.Throws<IOException>(() => linked.Stage());
        Assert.Empty(Directory.EnumerateFileSystemEntries(linked.Outside));

        using var dangling = new Setup();
        File.CreateSymbolicLink(dangling.Staged, Path.Combine(dangling.Outside, "missing"));
        Assert.Throws<IOException>(() => dangling.Stage());
        Assert.False(Path.Exists(Path.Combine(dangling.Outside, "missing")));
    }
}
