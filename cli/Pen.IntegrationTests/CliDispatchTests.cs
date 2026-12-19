using System.Text.RegularExpressions;

namespace Pen.IntegrationTests;

/// <summary>The installed pen's command line: version, help, usage errors, pen init, pen tools, pen ls, pen home,
/// pen completion and where --port and --tool go.</summary>
public sealed class CliDispatchTests(IntegrationFixture fixture) : IClassFixture<IntegrationFixture>
{
    private PenCli Cli => fixture.Cli;

    [Fact(DisplayName = "pen --version")]
    public void PrintsItsVersion()
    {
        var result = Cli.Run("--version");

        Assert.Matches(new Regex("^pen [0-9]", RegexOptions.Multiline), result.Stdout);
    }

    [Fact(DisplayName = "pen runs from fish")]
    public void RunsFromFish()
    {
        var fish = IntegrationEnvironment.FindOnPath("fish");
        Assert.SkipWhen(fish == null, "fish not installed: skipped the fish check");

        var result = Cli.Wrap(fish, "-c", $"{ShellQuote.Quote(IntegrationEnvironment.PenPath)} --version").Run();

        Assert.True(result.ExitCode == 0, result.Describe());
    }

    [Fact(DisplayName = "pen --version runs from a removed directory")]
    public void VersionRunsFromARemovedDirectory()
    {
        var result = RunFromRemovedDirectory("--version");

        Assert.True(
            result.ExitCode == 0 && Regex.IsMatch(result.Stdout, "^pen [0-9]", RegexOptions.Multiline),
            result.Describe());
    }

    [Fact(DisplayName = "...and pen init there says it can't read the current directory (exit 1)")]
    public void InitFromARemovedDirectorySaysWhy()
    {
        var result = RunFromRemovedDirectory("init");

        Assert.True(
            result.IsRefusal("pen: error: pen can't read the current directory: it was removed, or its permissions "
                + "or a parent's were changed\n  hint: fix that (chmod u+rwx . if it's only this directory's) or cd "
                + "to the project, then try again\n") && result.ExitCode == 1,
            result.Describe());
    }

    /// <summary>Runs pen with <paramref name="args"/> from a directory that's removed before it starts.</summary>
    private CommandResult RunFromRemovedDirectory(params string[] args)
    {
        var dir = Path.Combine(fixture.Scratch, "removed-" + Guid.NewGuid().ToString("N"));
        const string script = "mkdir \"$1\" && cd \"$1\" && rmdir \"$1\" && shift && exec \"$@\"";
        return Cli.Wrap("/bin/sh", ["-c", script, "sh", dir, IntegrationEnvironment.PenPath, .. args]).Run();
    }

    [Fact(DisplayName = "pen --help lists the subcommands")]
    public void HelpListsTheSubcommands()
    {
        var help = Cli.Run("--help").Stdout;

        Assert.Multiple(
            () => Assert.Contains("USAGE:\n  pen ", help, StringComparison.Ordinal),
            () => Assert.Contains("\n  allow <domain>", help, StringComparison.Ordinal),
            () => Assert.Contains("\n  deny <domain>", help, StringComparison.Ordinal),
            () => Assert.Contains("\n  upgrade ", help, StringComparison.Ordinal),
            () => Assert.Contains("\n  tools ", help, StringComparison.Ordinal),
            () => Assert.Contains("\n  list, ls, ps ", help, StringComparison.Ordinal),
            () => Assert.Contains("\n  home ", help, StringComparison.Ordinal));
    }

    [Fact(DisplayName = "pen deny --help describes it, and pen deny '*' is a usage error")]
    public void DenyHasHelp_AndRefusesTheStar()
    {
        var help = Cli.Run("deny", "--help");
        var star = Cli.Run("deny", "*");

        Assert.Multiple(
            () => Assert.True(
                help.ExitCode == 0 && help.Stdout.Contains("USAGE:\n  pen deny ", StringComparison.Ordinal),
                help.Describe()),
            () => Assert.True(star.IsUsageError("pen: error: \"*\" would block everything"), star.Describe()));
    }

    [Fact(DisplayName = "pen init writes .pen/config.toml with the tools, hide and protect it finds, and says so")]
    public void InitWritesTheDetectedSettings()
    {
        var project = fixture.CreateProject();
        File.WriteAllText(Path.Combine(project.Dir, "go.mod"), "module example.com/integration\n");
        File.WriteAllText(Path.Combine(project.Dir, ".env"), "SECRET=integration\n");
        File.WriteAllText(Path.Combine(project.Dir, ".envrc"), "use flake\n");
        Directory.CreateDirectory(Path.Combine(project.Dir, ".vscode"));
        var cli = Cli.WithWorkingDirectory(project.Dir);

        var first = cli.Run("init");
        var second = cli.Run("init");

        var path = Path.Combine(project.Dir, ".pen", "config.toml");
        var active = File.Exists(path) ? ReadActiveLines(path) : [];
        Assert.Multiple(
            () => Assert.True(
                first.ExitCode == 0 && first.HasLineStartingWith("pen: created .pen/config.toml")
                    && first.HasLineStartingWith("  tools: go (go.mod)")
                    && first.HasLineStartingWith("  hide: .env (found .env)")
                    && first.HasLineStartingWith("  protect: .vscode/, .envrc"),
                first.Describe()),
            () => Assert.Equal(
                ["tools = [\"go\"]", "hide = [", "\".env\",", "]", "protect = [", "\".vscode/\",", "\".envrc\",", "]"],
                active),
            () => Assert.True(
                second.ExitCode == 1 && second.Output.Contains(
                    ".pen/config.toml already exists: edit it", StringComparison.Ordinal),
                second.Describe()));
    }

    [Fact(DisplayName = "pen init --help describes it")]
    public void InitHasHelp()
    {
        var help = Cli.Run("init", "--help");

        Assert.True(
            help.ExitCode == 0 && help.Stdout.Contains("USAGE:\n  pen init ", StringComparison.Ordinal),
            help.Describe());
    }

    [Fact(DisplayName = "pen --port 0 is a usage error (exit 2), before any session")]
    public void PortZeroIsAUsageError() => AssertBadPort("--port", "0");

    [Fact(DisplayName = "pen -p 0 claude is a usage error (exit 2), before any session")]
    public void ShortPortZeroIsAUsageError() => AssertBadPort("-p", "0", "claude");

    [Fact(DisplayName = "--port with a subcommand is a usage error")]
    public void PortWithASubcommandIsAUsageError()
    {
        var result = Cli.Run("--port", "8765", "allow");

        Assert.True(result.IsUsageError("--port goes only with a command to run, not pen allow"), result.Describe());
    }

    [Fact(DisplayName = "pen --help documents --port")]
    public void HelpDocumentsPort() =>
        Assert.Contains("--port <n>", Cli.Run("--help").Stdout, StringComparison.Ordinal);

    [Fact(DisplayName = "pen run --help documents --port and ports")]
    public void RunHelpDocumentsPortAndPorts()
    {
        var help = Cli.Run("run", "--help").Stdout;

        Assert.Multiple(
            () => Assert.Contains("--port <n>", help, StringComparison.Ordinal),
            () => Assert.Contains("ports = [", help, StringComparison.Ordinal));
    }

    [Fact(DisplayName = "pen --port=8765 -p 8766 starts a session")]
    public void PortsStartASession()
    {
        var result = Cli.Run("--port=8765", "-p", "8766", "run", "true");

        Assert.True(result.ExitCode == 0, result.Describe());
    }

    [Fact(DisplayName = "...and --port after the command is the command's")]
    public void PortAfterTheCommandIsTheCommands()
    {
        var result = Cli.Run("run", "sh", "-c", "echo \"[$*]\"", "_", "--port", "8765");

        Assert.Contains("[--port 8765]", result.Stdout, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "pen --help documents --tool")]
    public void HelpDocumentsTool() =>
        Assert.Contains("--tool <spec>", Cli.Run("--help").Stdout, StringComparison.Ordinal);

    [Fact(DisplayName = "pen tools lists the agents outside a session")]
    public void ToolsWorksOutsideASession()
    {
        var result = Cli.Run("tools");

        Assert.True(
            result.ExitCode == 0 && result.Stdout.Contains("claude", StringComparison.Ordinal), result.Describe());
    }

    [Fact(DisplayName = "pen ls lists the running sessions, as pen ps does")]
    public void LsIsPs()
    {
        var ls = Cli.Run("ls");
        var ps = Cli.Run("ps");

        Assert.True(ls.ExitCode == 0 && ps.ExitCode == 0, ls.Describe() + ps.Describe());
        Assert.Equal(ps.Stderr, ls.Stderr);
        // Another project's session may start or age between the two calls, so the age column is left out: with
        // no sessions the table is absent and both are empty.
        Assert.Equal(WithoutAge(ps.Stdout), WithoutAge(ls.Stdout));
    }

    /// <summary>Drops the AGE column, the seventh, from pen ps's tab-separated table.</summary>
    private static string[] WithoutAge(string table) =>
    [
        .. table.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => string.Join('\t', line.Split('\t').Where((_, i) => i != 6))),
    ];

    [Fact(DisplayName = "pen home prints the repo's sandbox home, which the first session made")]
    public void HomePrintsTheSandboxHome()
    {
        var result = Cli.Run("home");

        Assert.True(
            result.ExitCode == 0 && result.Stdout == Path.Combine(fixture.RuntimeDir, "home") + "\n"
                && result.Stderr.Length == 0,
            result.Describe());
    }

    [Fact(DisplayName = "...and with a broken user config, still prints it, saying it doesn't exist yet there")]
    public void HomeWorksWithABrokenUserConfig()
    {
        var home = new FakeHome(Path.Combine(fixture.Scratch, "broken-config-home"));
        Directory.CreateDirectory(home.ConfigDir);
        File.WriteAllText(home.ConfigPath, "allow = [\n");

        var result = PenCli.CreateFor(home, fixture.Project.Dir).Run("home");

        var runtimeDir = home.GetRuntimeDir(fixture.Key);
        Assert.True(
            result.ExitCode == 0 && result.Stdout == Path.Combine(runtimeDir, "home") + "\n"
                && result.Stderr == $"pen: ~/.local/state/pen/{fixture.Key}/home doesn't exist yet: a session here "
                    + "creates it\n",
            result.Describe());
        Assert.False(Directory.Exists(runtimeDir), $"pen home created {runtimeDir}");
    }

    [Theory(DisplayName = "pen completion prints a script that its shell parses")]
    [InlineData("bash", "complete -o default -F _pen_complete pen")]
    [InlineData("zsh", "#compdef pen")]
    [InlineData("fish", "complete -c pen ")]
    public void CompletionPrintsAScriptItsShellParses(string shell, string registration)
    {
        var script = Cli.Run("completion", shell);

        Assert.True(
            script.ExitCode == 0 && script.Stderr.Length == 0
                && script.Stdout.Contains(registration, StringComparison.Ordinal),
            script.Describe());

        var path = IntegrationEnvironment.FindOnPath(shell);
        Assert.SkipWhen(path == null, $"{shell} not installed: skipped the check of its script");
        var file = Path.Combine(fixture.Scratch, "completion." + shell);
        File.WriteAllText(file, script.Stdout);
        var parsed = Cli.Wrap(path, "-n", file).Run();

        Assert.True(parsed.ExitCode == 0 && parsed.Output.Length == 0, parsed.Describe());
    }

    [Fact(DisplayName = "pen completion query offers a linked worktree, and with no HOME no sessions, quietly")]
    public void CompletionQueryOffersAWorktree_AndNeedsNoHome()
    {
        var project = fixture.CreateProject();
        var worktree = Path.Combine(fixture.Scratch, "completed-worktree");
        project.RunGit("worktree", "add", "-q", "-b", "completed", worktree);
        var cli = Cli.WithWorkingDirectory(project.Dir);
        var homeless = cli.WithEnvironment("HOME", null);

        var relative = cli.Run("completion", "query", "--", "worktree", "remove", "");
        var absolute = homeless.Run("completion", "query", "--", "worktree", "remove", "/");
        var sessions = homeless.Run("completion", "query", "--", "attach", "--session", "");

        var fromProject = Path.GetRelativePath(project.Dir, worktree);
        Assert.Multiple(
            () => Assert.True(
                relative.ExitCode == 0 && relative.Stdout == $"files\n{fromProject}\tcompleted\n"
                    && relative.Stderr.Length == 0,
                relative.Describe()),
            () => Assert.True(
                absolute.ExitCode == 0 && absolute.Stdout == $"files\n{worktree}\tcompleted\n"
                    && absolute.Stderr.Length == 0,
                absolute.Describe()),
            () => Assert.True(
                sessions.ExitCode == 0 && sessions.Stdout == "none\n" && sessions.Stderr.Length == 0,
                sessions.Describe()));
    }

    [Fact(DisplayName = "an LD_PRELOAD in the user's [env] is refused before any session")]
    public void LdPreloadInTheUsersEnvIsRefused()
    {
        var home = new FakeHome(Path.Combine(fixture.Scratch, "ld-preload-home"));
        Directory.CreateDirectory(home.SeedDir);
        home.WriteConfig("[env]", "LD_PRELOAD = \"/home/agent/x.so\"");

        var result = PenCli.CreateFor(home, fixture.Project.Dir).Run("run", "true");

        var runtimeDir = home.GetRuntimeDir(fixture.Key);
        Assert.True(
            result.ExitCode == 1 && result.Stdout.Length == 0
                && result.Stderr == "pen: error: ~/.config/pen/config.toml: env.LD_PRELOAD: LD_PRELOAD would point "
                    + "glibc at files while the sandbox starts as root, so it can't be set\n",
            result.Describe());
        Assert.False(Directory.Exists(runtimeDir), $"pen run created {runtimeDir}");
    }

    [Fact(DisplayName = "pen --tool nope is a usage error (exit 2), before any session")]
    public void UnknownToolIsAUsageError() => AssertBadTool("--tool", "nope");

    [Fact(DisplayName = "a shell-like tool version is refused by the recipe's regex in the AOT build")]
    public void ShellLikeToolVersionIsRefused()
    {
        var result = Cli.Run("--tool", "pen-test:$(touch /tmp/x)");

        Assert.True(result.IsUsageError("isn't a valid version of pen-test"), result.Describe());
    }

    [Fact(DisplayName = "pen --tool runs the session with the tool installed")]
    public void ToolIsInstalledInTheSession()
    {
        var result = Cli.Run("--tool", "pen-test", "run", "pen-test");

        Assert.True(result.CapturedStdout == "1", result.Describe());
    }

    /// <summary>Reads a config file's lines that aren't blank or comments, trimmed and without trailing
    /// comments.</summary>
    private static List<string> ReadActiveLines(string path) =>
        File.ReadAllLines(path)
            .Select(line => line.Split(" #", 2)[0].Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToList();

    private void AssertBadPort(params string[] args)
    {
        var result = Cli.Run(args);

        Assert.True(result.ExitCode == 2 && result.HasLineStartingWith("pen: error: --port: "), result.Describe());
    }

    private void AssertBadTool(params string[] args)
    {
        var result = Cli.Run(args);

        Assert.True(result.ExitCode == 2 && result.HasLineStartingWith("pen: error: --tool"), result.Describe());
    }
}
