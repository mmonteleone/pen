using System.Text.Json;

namespace Pen.Tests;

public class SeedTests
{
    private static readonly string[] Expected =
    [
        ".claude/CLAUDE.md", ".claude/settings.json",
        ".codex/AGENTS.md", ".codex/config.toml",
    ];

    private static string DefaultsGitConfig(HostEnv host) => Path.Combine(host.DefaultsDir, ".gitconfig");

    [Fact]
    public void TheDefaultsEmbedEveryAgentFile_AndNoGitConfig()
    {
        var names = Embedded.ListUnder(HomeDefaults.FilesPrefix).Select(n => n[HomeDefaults.FilesPrefix.Length..]).Order(StringComparer.Ordinal);
        Assert.Equal(Expected.Order(StringComparer.Ordinal), names);
        Assert.Contains("@NAME@", Embedded.ReadText(HomeDefaults.GitConfigTemplate));
        Assert.Empty(Embedded.ListUnder("templates/home/"));
    }

    [Fact]
    public void FirstRunCreatesAnEmptySeed_AndRendersTheDefaultsIdentity()
    {
        using var t = new TempDir();
        var host = t.Host();
        UserConfigInitializer.EnsureExists(host, () => new GitIdentity("Ann \"A\" O'Neil", @"ann\x@example.com"));

        Assert.True(Directory.Exists(host.SeedDir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(host.SeedDir));
        Assert.Equal([".gitconfig"], Directory.EnumerateFileSystemEntries(host.DefaultsDir).Select(Path.GetFileName));
        var gitconfig = File.ReadAllText(DefaultsGitConfig(host));
        Assert.Contains("\tname = \"Ann \\\"A\\\" O'Neil\"\n", gitconfig);
        Assert.Contains("\temail = \"ann\\\\x@example.com\"\n", gitconfig);
        Assert.DoesNotContain("@NAME@", gitconfig);
        Assert.Empty(Directory.EnumerateFileSystemEntries(host.ConfigDir, "*.tmp-*"));

        // git reads the identity back exactly.
        var r = Git.Run(t.Path, "config", "--file", DefaultsGitConfig(host), "user.name");
        Assert.Equal("Ann \"A\" O'Neil\n", r);
    }

    [Fact]
    public void AMissingIdentityIsLeftCommentedOut()
    {
        var text = HomeDefaults.BuildGitConfig(Embedded.ReadText(HomeDefaults.GitConfigTemplate), null, "");
        Assert.Contains("#\tname = Your Name", text);
        Assert.Contains("#\temail = you@example.com", text);
    }

    [Fact]
    public void TheDefaultsIdentityIsNeverRewritten_NorAskedForAgain()
    {
        using var t = new TempDir();
        var host = t.Host();
        UserConfigInitializer.EnsureExists(host, () => new GitIdentity("N", "e@x.io"));

        File.WriteAllText(DefaultsGitConfig(host), "mine");
        UserConfigInitializer.EnsureExists(host, () => throw new InvalidOperationException("not asked again"));
        Assert.Equal("mine", File.ReadAllText(DefaultsGitConfig(host)));

        // A removed .gitconfig stays removed while its dir is there.
        File.Delete(DefaultsGitConfig(host));
        UserConfigInitializer.EnsureExists(host, () => throw new InvalidOperationException("not asked again"));
        Assert.False(File.Exists(DefaultsGitConfig(host)));
    }

    [Fact]
    public void AnExistingSeedIsNeverRewritten_AndTheDefaultsAreAddedBesideIt()
    {
        using var t = new TempDir();
        var host = t.Host();
        // As an older Pen left it: config and a seed with its starter files, and no defaults dir.
        Directory.CreateDirectory(host.ConfigDir);
        File.WriteAllText(host.UserConfigPath, "# mine\n");
        Directory.CreateDirectory(Path.Combine(host.SeedDir, ".claude"));
        File.WriteAllText(Path.Combine(host.SeedDir, ".gitconfig"), "seed identity");
        File.WriteAllText(Path.Combine(host.SeedDir, ".claude", "settings.json"), "{}");

        UserConfigInitializer.EnsureExists(host, () => new GitIdentity("N", "e@x.io"));

        Assert.Equal("# mine\n", File.ReadAllText(host.UserConfigPath));
        Assert.Equal("seed identity", File.ReadAllText(Path.Combine(host.SeedDir, ".gitconfig")));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(host.SeedDir, ".claude", "settings.json")));
        Assert.Equal([".claude", ".gitconfig"],
            Directory.EnumerateFileSystemEntries(host.SeedDir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Contains("\tname = \"N\"\n", File.ReadAllText(DefaultsGitConfig(host)));
    }

    [Fact]
    public void ASymlinkAtTheSeedOrTheDefaults_IsLeftAlone()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.ConfigDir);
        File.CreateSymbolicLink(host.SeedDir, Path.Combine(t.Path, "missing-seed"));
        File.CreateSymbolicLink(host.DefaultsDir, Path.Combine(t.Path, "missing-defaults"));

        UserConfigInitializer.EnsureExists(host, () => throw new InvalidOperationException("not asked"));

        Assert.False(Path.Exists(Path.Combine(t.Path, "missing-seed")));
        Assert.False(Path.Exists(Path.Combine(t.Path, "missing-defaults")));
    }

    [Fact]
    public void TheTemplatesCarryTheSandboxSettings_AndNoPersonalDefaults()
    {
        using var settings = JsonDocument.Parse(Embedded.ReadText(HomeDefaults.FilesPrefix + ".claude/settings.json"));
        var root = settings.RootElement;
        Assert.Equal("bypassPermissions", root.GetProperty("permissions").GetProperty("defaultMode").GetString());
        Assert.False(root.TryGetProperty("attribution", out _));

        // No MCP servers: a CodeGraph entry needs the codegraph tool, which the defaults can't assume.
        var codex = Embedded.ReadText(HomeDefaults.FilesPrefix + ".codex/config.toml");
        Assert.Contains("approval_policy = \"never\"", codex);
        Assert.DoesNotContain("mcp_servers", codex);
        Assert.DoesNotContain("codegraph", codex);
    }

    [Fact]
    public void BothInstructionFilesCarryTheSandboxNote()
    {
        foreach (var f in new[] { ".claude/CLAUDE.md", ".codex/AGENTS.md" })
        {
            var text = Embedded.ReadText(HomeDefaults.FilesPrefix + f);
            Assert.Contains("CONNECT tunnel failed", text);
            Assert.Contains("Don't work around it.", text);
            Assert.Contains("`.git/config` is read-only here.", text);
            Assert.Contains("are moved aside: make them under `/tmp` instead.", text);
            Assert.Contains("fail with `Permission denied`", text);
        }
    }
}

/// <summary>An upgrader whose ~/.config/pen Pen can't write still runs every command, warned that there's no
/// defaults dir.</summary>
[Collection(nameof(LockAndProcessTests))] // it captures the console
public class ReadOnlyConfigDirTests
{
    [Fact]
    public void AReadOnlyConfigDir_WithItsSeed_WarnsOfTheDefaults_AndWritesNothing()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root writes any directory");
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.SeedDir);
        File.WriteAllText(host.UserConfigPath, "# mine\n");
        File.SetUnixFileMode(host.ConfigDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var stderr = Console.Error;
        var captured = new StringWriter();
        try
        {
            Console.SetError(captured);
            UserConfigInitializer.EnsureExists(host, () => new GitIdentity("N", "e@x.io"));
        }
        finally
        {
            Console.SetError(stderr);
            File.SetUnixFileMode(host.ConfigDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var text = captured.ToString();
        Assert.StartsWith($"pen: warning: couldn't create {host.Display(host.DefaultsDir)}/, so sandbox homes get no default Git identity\n", text);
        var staging = Out.Field($"{host.DefaultsDir}.tmp-{Environment.ProcessId}");
        Assert.Contains($"\n  permission denied: {staging}\n", text);
        Assert.DoesNotContain("Access to the path", text, StringComparison.Ordinal);
        Assert.Contains($"hint: make {host.Display(host.ConfigDir)}/ writable, or add {host.Display(host.DefaultsDir)}/.gitconfig yourself", text);
        Assert.Equal(1, text.Split('\n').Count(line => line.Contains("warning:", StringComparison.Ordinal)));
        Assert.Equal([ConfigLoader.FileName, "home"],
            Directory.EnumerateFileSystemEntries(host.ConfigDir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("# mine\n", File.ReadAllText(host.UserConfigPath));
    }
}
