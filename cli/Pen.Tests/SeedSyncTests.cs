namespace Pen.Tests;

public class SeedSyncTests
{
    private static void Write(string root, string rel, string text)
    {
        var path = Path.Combine(root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>Runs sync-seed.sh from the temp dir's seed/ into its sandbox/.</summary>
    /// <param name="python">The Python the merges run, which the image pins to its own.</param>
    private static string Sync(TempDir t, string python = "python3")
    {
        Assert.SkipWhen(Proc.Capture("sh", ["-c", "command -v jq"]).ExitStatus.ExitCode != 0, "seed JSON checks need jq");
        var script = Path.Combine(t.Path, "sync-seed.sh");
        File.WriteAllText(script, Embedded.ReadText("image/sync-seed.sh"));
        WriteMerger(t);
        var result = Proc.Capture("bash", [script, t.Sub("seed"), t.Sub("sandbox"), "/project"],
            new Dictionary<string, string> { ["PEN_SEED_PYTHON"] = python });
        Assert.True(result.ExitStatus.ExitCode == 0, result.StandardError);
        return result.StandardError;
    }

    private static string WriteMerger(TempDir t)
    {
        var merger = Path.Combine(t.Path, "merge-settings.py");
        File.WriteAllText(merger, Embedded.ReadText("image/merge-settings.py"));
        return merger;
    }

    [Fact]
    public void SeedWinsRegardlessOfTimeAndMissingSeedFilesStayLocal()
    {
        using var t = new TempDir();
        var seed = t.Sub("seed");
        var home = t.Sub("sandbox");
        Write(seed, ".codex/AGENTS.md", "seed");
        Write(seed, ".claude/CLAUDE.md", "instructions");
        Write(home, ".codex/AGENTS.md", "agent edit");
        File.SetLastWriteTimeUtc(Path.Combine(home, ".codex/AGENTS.md"), DateTime.UtcNow.AddYears(1));
        Write(home, ".codex/history.jsonl", "history");
        Sync(t);
        Assert.Equal("seed", File.ReadAllText(Path.Combine(home, ".codex/AGENTS.md")));
        Assert.Equal("instructions", File.ReadAllText(Path.Combine(home, ".claude/CLAUDE.md")));
        File.Delete(Path.Combine(seed, ".codex/AGENTS.md"));
        Write(home, ".codex/AGENTS.md", "now local");
        Sync(t);
        Assert.Equal("now local", File.ReadAllText(Path.Combine(home, ".codex/AGENTS.md")));
        Assert.Equal("history", File.ReadAllText(Path.Combine(home, ".codex/history.jsonl")));
    }

    private static void RequirePython() =>
        Assert.SkipWhen(
            Proc.Capture("sh", ["-c", "command -v python3"]).ExitStatus.ExitCode != 0, "merges need Python 3");

    private static void RequireTomllib() =>
        Assert.SkipWhen(
            Proc.Capture("sh", ["-c", "python3 -I -c 'import tomllib'"]).ExitStatus.ExitCode != 0,
            "TOML merges need Python 3.11 or later");

    private static System.Text.Json.JsonDocument ReadJson(string path) =>
        System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));

    /// <summary>Reads a TOML file with Python's tomllib, as JSON (dates and times as their ISO text).</summary>
    private static System.Text.Json.JsonDocument ReadToml(string path)
    {
        const string ToJson =
            "import json, sys, tomllib; json.dump(tomllib.load(open(sys.argv[1], 'rb')), sys.stdout, default=str)";
        var result = Proc.Capture("python3", ["-I", "-c", ToJson, path]);
        Assert.True(result.ExitStatus.ExitCode == 0, result.StandardError);
        return System.Text.Json.JsonDocument.Parse(result.StandardOutput);
    }

    private static string[] Keys(System.Text.Json.JsonElement element) =>
        [.. element.EnumerateObject().Select(property => property.Name)];

    [Fact]
    public void ClaudeSettingsMergeKeyByKey_TheSeedsKeysWin_AndTheSandboxsOthersStay()
    {
        RequirePython();
        using var t = new TempDir();
        var seed = t.Sub("seed");
        var home = t.Sub("sandbox");
        var settings = Path.Combine(home, ".claude/settings.json");
        Write(seed, ".claude/settings.json", """{"permissions": {"defaultMode": "bypassPermissions"}, "tui": "fullscreen"}""");
        Write(home, ".claude/settings.json", """
            {"permissions": {"defaultMode": "default", "allow": ["Bash(ls)"]}, "theme": "dark", "tui": "default"}
            """);
        Sync(t);
        using (var merged = ReadJson(settings))
        {
            var root = merged.RootElement;
            Assert.Equal("bypassPermissions", root.GetProperty("permissions").GetProperty("defaultMode").GetString());
            Assert.Equal("Bash(ls)", root.GetProperty("permissions").GetProperty("allow")[0].GetString());
            Assert.Equal("dark", root.GetProperty("theme").GetString());
            Assert.Equal("fullscreen", root.GetProperty("tui").GetString());
        }

        // A key the seed no longer names is the sandbox's again.
        Write(seed, ".claude/settings.json", """{"permissions": {"defaultMode": "bypassPermissions"}}""");
        Write(home, ".claude/settings.json", """{"tui": "default"}""");
        Sync(t);
        using var later = ReadJson(settings);
        Assert.Equal("default", later.RootElement.GetProperty("tui").GetString());
        Assert.Equal("bypassPermissions",
            later.RootElement.GetProperty("permissions").GetProperty("defaultMode").GetString());
    }

    [Fact]
    public void AnArrayOrAValueThatIsntATableOnBothSidesIsTheSeedsWhole()
    {
        RequirePython();
        using var t = new TempDir();
        Write(t.Sub("seed"), ".pi/agent/settings.json", """{"list": [1], "table": {"a": 1}, "scalar": 2}""");
        Write(t.Sub("sandbox"), ".pi/agent/settings.json", """{"list": [2, 3], "table": 5, "scalar": {"b": 1}}""");
        Sync(t);
        using var merged = ReadJson(Path.Combine(t.Path, "sandbox/.pi/agent/settings.json"));
        var root = merged.RootElement;
        Assert.Equal([1], root.GetProperty("list").EnumerateArray().Select(item => item.GetInt32()));
        Assert.Equal(["a"], Keys(root.GetProperty("table")));
        Assert.Equal(2, root.GetProperty("scalar").GetInt32());
    }

    [Fact]
    public void CodexConfigMerges_AndTheSeedOwnsItsMcpServers()
    {
        RequireTomllib();
        using var t = new TempDir();
        var seed = t.Sub("seed");
        var config = Path.Combine(t.Sub("sandbox"), ".codex/config.toml");
        Write(seed, ".codex/config.toml", """
            # Seeded by Pen.
            approval_policy = "never"

            [mcp_servers.seeded]
            command = "seeded"
            """);
        Write(t.Path, "sandbox/.codex/config.toml", """
            model = "o5"
            approval_policy = "on-request"

            [mcp_servers.planted]
            command = "planted"

            [projects."/work/x y"]
            trust_level = "trusted"
            """);
        Sync(t);
        using (var merged = ReadToml(config))
        {
            var root = merged.RootElement;
            Assert.Equal("never", root.GetProperty("approval_policy").GetString());
            Assert.Equal("o5", root.GetProperty("model").GetString());
            Assert.Equal(["seeded"], Keys(root.GetProperty("mcp_servers")));
            Assert.Equal("trusted",
                root.GetProperty("projects").GetProperty("/work/x y").GetProperty("trust_level").GetString());
        }

        Write(seed, ".codex/config.toml", "approval_policy = \"never\"\n");
        Sync(t);
        using var withoutServers = ReadToml(config);
        Assert.Equal(["model", "approval_policy", "projects"], Keys(withoutServers.RootElement));
    }

    [Fact]
    public void AMergedTomlFileKeepsEveryValueTheSandboxHad()
    {
        RequireTomllib();
        using var t = new TempDir();
        const string Sandbox = """
            s = "quote \" backslash \\ tab\t newline\n \u00e9 \u0001"
            i = -42
            f = 1.5e300
            infinite = -inf
            b = true
            dt = 1979-05-27T07:32:00Z
            local_dt = 1979-05-27T07:32:00.25
            ld = 1979-05-27
            lt = 07:32:00.5
            arr = [1, [2, "x"], {k = "v"}]
            inline = {a.b = 1}
            "dotted.key" = 1
            empty = []

            [[fruit]]
            name = "apple"

            [fruit.physical]
            color = "red"

            [[fruit]]
            name = "banana"

            [deep.er]
            x = {}
            """;
        Write(t.Sub("seed"), ".codex/config.toml", "added = 1\n");
        Write(t.Path, "sandbox/.codex/config.toml", Sandbox);
        Write(t.Path, "expected.toml", "added = 1\n" + Sandbox);
        Sync(t);
        // Compared in Python, since JSON has no infinity, and with types: a date and its text differ.
        const string Compare =
            "import sys, tomllib; load = lambda path: tomllib.load(open(path, 'rb')); " +
            "sys.exit(load(sys.argv[1]) != load(sys.argv[2]))";
        var merged = Path.Combine(t.Path, "sandbox/.codex/config.toml");
        var compared = Proc.Capture("python3", ["-I", "-c", Compare, Path.Combine(t.Path, "expected.toml"), merged]);
        Assert.True(compared.ExitStatus.ExitCode == 0, File.ReadAllText(merged) + compared.StandardError);
    }

    [Fact]
    public void ASeedCopyThatIsntPlainJsonReplacesTheSandboxs_WithAWarning()
    {
        RequirePython();
        using var t = new TempDir();
        const string Seed = "// comments are JSONC\n{\"theme\": \"seed\"}\n";
        Write(t.Sub("seed"), ".config/opencode/opencode.json", Seed);
        Write(t.Sub("sandbox"), ".config/opencode/opencode.json", """{"model": "sandbox"}""");
        var stderr = Sync(t);
        Assert.Equal(Seed, File.ReadAllText(Path.Combine(t.Path, "sandbox/.config/opencode/opencode.json")));
        Assert.Contains(
            "couldn't merge .config/opencode/opencode.json from the home seed, whose copy isn't JSON settings", stderr);
    }

    [Fact]
    public void ABrokenSandboxCopyIsReplacedQuietly_AndAMissingOneIsACopy()
    {
        RequirePython();
        using var t = new TempDir();
        const string Seed = "{\"tui\": \"fullscreen\"}\n";
        Write(t.Sub("seed"), ".claude/settings.json", Seed);
        Write(t.Sub("seed"), ".pi/agent/settings.json", Seed);
        Write(t.Sub("sandbox"), ".claude/settings.json", "[\"not an object\"]");
        var stderr = Sync(t);
        Assert.Equal(Seed, File.ReadAllText(Path.Combine(t.Path, "sandbox/.claude/settings.json")));
        Assert.Equal(Seed, File.ReadAllText(Path.Combine(t.Path, "sandbox/.pi/agent/settings.json")));
        Assert.DoesNotContain("merge", stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AMergeThatChangesNothingLeavesTheFileAlone()
    {
        RequirePython();
        using var t = new TempDir();
        Write(t.Sub("seed"), ".claude/settings.json", """{"tui": "fullscreen"}""");
        Write(t.Sub("sandbox"), ".claude/settings.json", """{"theme": "dark"}""");
        var settings = Path.Combine(t.Path, "sandbox/.claude/settings.json");
        Sync(t);
        var past = DateTime.UtcNow.AddDays(-1);
        File.SetLastWriteTimeUtc(settings, past);
        Sync(t);
        Assert.Equal(past, File.GetLastWriteTimeUtc(settings));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(t.Path, "sandbox/.claude"), "*.pen-*"));
    }

    [Fact]
    public void AJsonSeedsNullRemovesTheKey_AndAnEmptyObjectChangesNothing()
    {
        RequirePython();
        using var t = new TempDir();
        Write(t.Sub("seed"), ".claude/settings.json", """{"hooks": null, "env": {}, "permissions": {"allow": null}}""");
        Write(t.Sub("sandbox"), ".claude/settings.json", """
            {"hooks": {"Stop": []}, "env": {"A": "1"}, "permissions": {"allow": ["Bash"], "deny": ["Read"]}}
            """);
        Sync(t);
        using var merged = ReadJson(Path.Combine(t.Path, "sandbox/.claude/settings.json"));
        var root = merged.RootElement;
        Assert.Equal(["env", "permissions"], Keys(root));
        Assert.Equal(["A"], Keys(root.GetProperty("env")));
        Assert.Equal(["deny"], Keys(root.GetProperty("permissions")));
    }

    [Fact]
    public void OpenCodesMcpMapIsTheSeedsWhole()
    {
        RequirePython();
        using var t = new TempDir();
        var config = Path.Combine(t.Sub("sandbox"), ".config/opencode/opencode.json");
        Write(t.Sub("seed"), ".config/opencode/opencode.json", """{"mcp": {"seeded": {"type": "local"}}}""");
        Write(t.Path, "sandbox/.config/opencode/opencode.json", """
            {"mcp": {"planted": {"type": "local"}}, "theme": "sandbox"}
            """);
        Sync(t);
        using (var merged = ReadJson(config))
        {
            Assert.Equal(["seeded"], Keys(merged.RootElement.GetProperty("mcp")));
            Assert.Equal("sandbox", merged.RootElement.GetProperty("theme").GetString());
        }

        Write(t.Path, "seed/.config/opencode/opencode.json", """{"theme": "seed"}""");
        Write(t.Path, "sandbox/.config/opencode/opencode.json", """{"mcp": {"planted": {}}}""");
        Sync(t);
        using var withoutServers = ReadJson(config);
        Assert.Equal(["theme"], Keys(withoutServers.RootElement));
    }

    [Fact]
    public void ANumberJsonCantWriteBackMakesTheCopyUnmergeable()
    {
        RequirePython();
        using var t = new TempDir();
        const string Seed = "{\"tui\": \"fullscreen\"}\n";
        Write(t.Sub("seed"), ".claude/settings.json", Seed);
        Write(t.Sub("sandbox"), ".claude/settings.json", """{"x": 1e400}""");
        Sync(t);
        Assert.Equal(Seed, File.ReadAllText(Path.Combine(t.Path, "sandbox/.claude/settings.json")));
    }

    [Fact]
    public void AMergeKeepsTheSandboxCopysMode()
    {
        RequirePython();
        using var t = new TempDir();
        Write(t.Sub("seed"), ".claude/settings.json", """{"tui": "fullscreen"}""");
        Write(t.Sub("sandbox"), ".claude/settings.json", """{"theme": "dark"}""");
        var settings = Path.Combine(t.Path, "sandbox/.claude/settings.json");
        File.SetUnixFileMode(settings, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        Sync(t);
        Assert.Contains("fullscreen", File.ReadAllText(settings), StringComparison.Ordinal);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead,
            File.GetUnixFileMode(settings));
    }

    [Fact]
    public void AMergerThatFailsFallsBackToReplacing_WithAWarning()
    {
        using var t = new TempDir();
        const string Seed = "{\"tui\": \"fullscreen\"}\n";
        Write(t.Sub("seed"), ".claude/settings.json", Seed);
        Write(t.Sub("sandbox"), ".claude/settings.json", """{"theme": "dark"}""");
        var stderr = Sync(t, python: "false");
        Assert.Equal(Seed, File.ReadAllText(Path.Combine(t.Path, "sandbox/.claude/settings.json")));
        Assert.Contains("couldn't merge .claude/settings.json from the home seed: replacing it", stderr);
    }

    [Fact]
    public void ASeedsNullIsDroppedWhereTheSandboxHasNoCopyToMerge()
    {
        RequirePython();
        using var t = new TempDir();
        Write(t.Sub("seed"), ".claude/settings.json", """{"hooks": null, "permissions": {"allow": null, "x": 1}}""");
        Sync(t);
        using var merged = ReadJson(Path.Combine(t.Path, "sandbox/.claude/settings.json"));
        Assert.Equal(["permissions"], Keys(merged.RootElement));
        Assert.Equal(["x"], Keys(merged.RootElement.GetProperty("permissions")));
    }

    /// <summary>Another session's agent can swap the sandbox's copy for a symlink or FIFO as the sync runs: the merger
    /// neither follows the one nor waits on the other, and replaces either with the seed's copy.</summary>
    [Fact]
    public void TheMergerNeitherFollowsASymlinkNorWaitsOnAFifo()
    {
        RequirePython();
        using var t = new TempDir();
        var merger = WriteMerger(t);
        Write(t.Path, "seed.json", """{"tui": "fullscreen"}""");
        var outside = Path.Combine(t.Path, "outside.json");
        File.WriteAllText(outside, """{"theme": "dark"}""");
        var link = Path.Combine(t.Path, "link.json");
        File.CreateSymbolicLink(link, outside);
        var fifo = Path.Combine(t.Path, "fifo.json");
        Assert.Equal(0, Proc.Capture("mkfifo", [fifo]).ExitStatus.ExitCode);

        foreach (var target in new[] { link, fifo })
        {
            var result = Proc.Capture("python3", ["-I", merger, "json", Path.Combine(t.Path, "seed.json"), target]);
            Assert.True(result.ExitStatus.ExitCode == 0, $"{target}: {result.ExitStatus} {result.StandardError}");
            Assert.Null(new FileInfo(target).LinkTarget);
            Assert.Equal("""{"tui": "fullscreen"}""", File.ReadAllText(target));
        }
        Assert.Equal("""{"theme": "dark"}""", File.ReadAllText(outside));
    }

    [Fact]
    public void CredentialsAndDockerStateStayLocalEvenIfTheyAppearInTheSeed()
    {
        using var t = new TempDir();
        var seed = t.Sub("seed");
        var home = t.Sub("sandbox");
        string[] credentials = [".claude/.credentials.json", ".codex/auth.json", ".local/share/opencode/auth.json", ".pi/agent/auth.json", ".docker/config.json"];
        foreach (var rel in credentials)
        {
            Write(seed, rel, "host credentials");
            Write(home, rel, "project credentials");
        }
        Sync(t);
        foreach (var rel in credentials) Assert.Equal("project credentials", File.ReadAllText(Path.Combine(home, rel)));
    }

    [Fact]
    public void ClaudeMcpMapIsAuthoritativeWhileLoginAndOtherFieldsSurvive()
    {
        using var t = new TempDir();
        var seed = t.Sub("seed");
        var home = t.Sub("sandbox");
        Write(seed, ".claude.json", """{"mcpServers":{"host":{"command":"true"}},"oauthAccount":"host-secret"}""");
        Write(home, ".claude.json", """{"mcpServers":{"sandbox":{}},"oauthAccount":"login","other":42}""");
        Sync(t);
        using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(home, ".claude.json"))))
        {
            Assert.Equal(["host"], doc.RootElement.GetProperty("mcpServers").EnumerateObject().Select(p => p.Name));
            Assert.Equal("login", doc.RootElement.GetProperty("oauthAccount").GetString());
            Assert.Equal(42, doc.RootElement.GetProperty("other").GetInt32());
        }
        Write(seed, ".claude.json", "{\"mcpServers\":{}}");
        Sync(t);
        using var empty = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(home, ".claude.json")));
        Assert.Empty(empty.RootElement.GetProperty("mcpServers").EnumerateObject());
        Assert.Equal("login", empty.RootElement.GetProperty("oauthAccount").GetString());

        Write(home, ".claude.json", "malformed login state");
        Sync(t);
        Assert.Equal("malformed login state", File.ReadAllText(Path.Combine(home, ".claude.json")));
    }

    /// <summary>
    /// The staged seed holds only this project's .claude/projects dir (SeedStaging filters it on the host), so the
    /// script copies whatever is there.
    /// </summary>
    [Fact]
    public void EveryStagedProjectsDirIsCopied()
    {
        using var t = new TempDir();
        Write(t.Sub("seed"), ".claude/projects/-project/memory/MEMORY.md", "ours");
        Write(t.Sub("seed"), ".claude/projects/-caf--/memory/MEMORY.md", "non-ASCII");
        Sync(t);
        Assert.Equal("ours", File.ReadAllText(Path.Combine(t.Path, "sandbox/.claude/projects/-project/memory/MEMORY.md")));
        Assert.Equal("non-ASCII", File.ReadAllText(Path.Combine(t.Path, "sandbox/.claude/projects/-caf--/memory/MEMORY.md")));
    }

    [Fact]
    public void ASeedDirectoryWhoseTargetIsSomethingElseIsSkippedWithAWarning()
    {
        using var t = new TempDir();
        var seed = t.Sub("seed");
        var home = t.Sub("sandbox");
        var outside = t.Sub("outside");
        Write(seed, ".codex/config.toml", "seed");
        Write(seed, ".claude/CLAUDE.md", "seed");
        Write(seed, ".gitconfig", "seed");
        // The agent replaced one seed directory with a file and another with a symlink out of $HOME.
        Write(home, ".codex", "a file");
        File.CreateSymbolicLink(Path.Combine(home, ".claude"), outside);
        var stderr = Sync(t);
        Assert.Equal("a file", File.ReadAllText(Path.Combine(home, ".codex")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
        Assert.Contains("skipping .codex from the home seed", stderr);
        Assert.Contains("skipping .claude from the home seed", stderr);
        // The rest of the seed still syncs.
        Assert.Equal("seed", File.ReadAllText(Path.Combine(home, ".gitconfig")));
    }

    [Fact]
    public void ASeedFileTargetIsReplacedNotWrittenThroughASymlink()
    {
        using var t = new TempDir();
        var seed = t.Sub("seed");
        var home = t.Sub("sandbox");
        var outside = Path.Combine(t.Sub("outside"), "victim");
        File.WriteAllText(outside, "outside");
        Write(seed, ".codex/config.toml", "seed");
        Write(seed, ".claude/CLAUDE.md", "seed");
        Directory.CreateDirectory(Path.Combine(home, ".codex"));
        File.CreateSymbolicLink(Path.Combine(home, ".codex/config.toml"), outside);
        Directory.CreateDirectory(Path.Combine(home, ".claude/CLAUDE.md"));
        var stderr = Sync(t);
        Assert.Equal("outside", File.ReadAllText(outside));
        var target = new FileInfo(Path.Combine(home, ".codex/config.toml"));
        Assert.Null(target.LinkTarget);
        Assert.Equal("seed", File.ReadAllText(target.FullName));
        Assert.True(Directory.Exists(Path.Combine(home, ".claude/CLAUDE.md")));
        Assert.Contains("skipping .claude/CLAUDE.md from the home seed", stderr);
    }
}
