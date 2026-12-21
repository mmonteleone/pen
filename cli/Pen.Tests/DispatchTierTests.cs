using System.Text;
using Pen.Platform;

namespace Pen.Tests;

/// <summary>
/// What each command sets up before it runs, through the built pen in a child process: help, version and the
/// listings need no host, nor does pen completion, pen ps, pen home, pen worktree list and pen worktree add no user
/// config, and pen sign and pen clean never read .pen/config.toml.
/// </summary>
public class DispatchTierTests
{
    /// <summary>The pen apphost built next to the tests.</summary>
    private static readonly string PenPath = Path.Combine(AppContext.BaseDirectory, "pen");

    /// <summary>A docker that records its calls and finds no volume, so nothing reaches the real daemon.</summary>
    private const string FakeDocker = """
        #!/bin/sh
        printf '%s\n' "$*" >> "$(dirname -- "$0")/calls"
        case "$1 $2" in "volume inspect") exit 1;; esac
        """;

    [Theory]
    [InlineData("--help")]
    [InlineData("--version")]
    [InlineData("allow", "--help")]
    [InlineData("tools")]
    [InlineData("allow", "--defaults")]
    [InlineData("completion", "bash")]
    [InlineData("completion", "zsh")]
    [InlineData("completion", "fish")]
    [InlineData("completion", "query", "--", "")]
    [InlineData("completion", "query", "--", "attach", "--session", "")]
    [InlineData("completion", "query", "--", "worktree", "remove", "")]
    public void HelpVersionAndListingsTouchNothingInHome_AndNeedNoHome(params string[] args)
    {
        using var t = new TempDir();
        var home = t.Sub("home");

        var withHome = RunPen(t, home, t.Sub("cwd"), args);
        var withoutHome = RunPen(t, home: null, t.Sub("cwd"), args);

        Assert.True(withHome.ExitCode == 0, withHome.Stderr);
        Assert.Empty(Directory.EnumerateFileSystemEntries(home));
        Assert.True(withoutHome.ExitCode == 0, withoutHome.Stderr);
        Assert.False(File.Exists(Path.Combine(t.Path, "bin", "calls")));
    }

    /// <summary>
    /// pen completion query runs no git and no docker, reads no config, creates nothing, and answers from a directory
    /// that's gone.
    /// </summary>
    [Fact]
    public void CompletionQueryStartsNothing_AndReadsNoConfig()
    {
        using var t = new TempDir();
        var home = t.Sub("home");
        File.WriteAllText(Path.Combine(t.Sub("home", ".config", "pen"), "config.toml"), "allow = [\n");
        var project = Git.Repo(t.Sub("proj"));
        Git.Run(project, "worktree", "add", "-q", "-b", "x", "../proj-x");
        Directory.CreateDirectory(Path.Combine(project, ".pen"));
        File.WriteAllText(Path.Combine(project, ".pen", "config.toml"), "docker = \"yes\"\n");
        var gitCalls = AddFakeGit(t);

        var worktrees = RunPen(t, home, project, "completion", "query", "--", "worktree", "remove", "");
        var sessions = RunPen(t, home, project, "completion", "query", "--", "attach", "--session", "");

        Assert.Equal(new PenResult(0, "files\n../proj-x\tx\n", ""), worktrees);
        Assert.Equal(new PenResult(0, "none\n", ""), sessions);
        Assert.False(Directory.Exists(Path.Combine(home, ".local")));
        Assert.False(File.Exists(gitCalls));
        Assert.False(File.Exists(Path.Combine(t.Path, "bin", "calls")));

        var startInfo = Proc.CreateStartInfo("/bin/sh",
            ["-c", "mkdir gone && cd gone && rmdir ../gone && exec \"$0\" completion query -- worktree remove ''",
                PenPath]);
        startInfo.WorkingDirectory = t.Path;
        startInfo.Environment["HOME"] = home;
        var gone = Proc.CaptureBytes(startInfo, timeout: TimeSpan.FromSeconds(60));
        Assert.Equal((0, "files\n", ""),
            (gone.ExitCode, Encoding.UTF8.GetString(gone.Stdout), Encoding.UTF8.GetString(gone.Stderr)));
    }

    [Theory]
    [InlineData("ps")]
    [InlineData("ls")]
    public void PsRunsWithoutTheUserConfig(params string[] args)
    {
        using var t = new TempDir();
        var home = t.Sub("home");

        var result = RunPen(t, home, t.Sub("cwd"), args);

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal("pen: no sessions running\n", result.Stderr);
        Assert.False(Directory.Exists(Path.Combine(home, ".config", "pen")));
    }

    /// <summary>
    /// pen attach runs at the host tier: with a broken project config, from a subdirectory, it creates no user config,
    /// runs no git and no docker, and says no session is running.
    /// </summary>
    [Fact]
    public void AttachRunsWithoutTheUserConfigOrTheProject()
    {
        using var t = new TempDir();
        var home = t.Sub("home");
        var project = Git.Repo(t.Sub("proj"));
        Directory.CreateDirectory(Path.Combine(project, ".pen"));
        File.WriteAllText(Path.Combine(project, ".pen", "config.toml"), "docker = \"yes\"\n");
        var gitCalls = AddFakeGit(t);

        var result = RunPen(t, home, t.Sub("proj", "src"), "attach", "make");

        Assert.Equal(1, result.ExitCode);
        Assert.Equal("pen: error: no session is running here\n  hint: pen ps lists the running sessions; " +
            "pen attach --session <id> attaches to one from any directory\n", result.Stderr);
        Assert.False(Directory.Exists(Path.Combine(home, ".config", "pen")));
        Assert.False(File.Exists(gitCalls));
        Assert.False(File.Exists(Path.Combine(t.Path, "bin", "calls")));
    }

    public static TheoryData<string, string> BrokenProjectConfigs => new()
    {
        { "allow = [\n", "pen: error: .pen/config.toml:2: " },
        { "[github]\nme = \"github_pat_x\"\n",
            "pen: error: .pen/config.toml: \"github\" belongs in ~/.config/pen/config.toml" },
        { "docker = \"yes\"\n", "pen: error: .pen/config.toml: docker must be true or false" },
    };

    [Theory]
    [MemberData(nameof(BrokenProjectConfigs))]
    public void SignAndCleanIgnoreABrokenProjectConfig(string config, string error)
    {
        using var t = new TempDir();
        var home = t.Sub("home");
        var project = Git.Repo(t.Sub("proj"));
        Directory.CreateDirectory(Path.Combine(project, ".pen"));
        File.WriteAllText(Path.Combine(project, ".pen", "config.toml"), config);

        // The config is one Pen refuses wherever it's read.
        var trust = RunPen(t, home, project, "trust");
        Assert.Equal(1, trust.ExitCode);
        Assert.Contains("\n" + error, "\n" + trust.Stderr);

        var sign = RunPen(t, home, project, "sign", "HEAD");
        var clean = RunPen(t, home, project, "clean");
        var stale = RunPen(t, home, project, "clean", "--stale");

        Assert.True(sign.ExitCode == 0, sign.Stderr);
        Assert.EndsWith("pen: nothing to sign: no commits in HEAD..HEAD\n", sign.Stderr);
        Assert.True(clean.ExitCode == 0, clean.Stderr);
        Assert.Matches("^pen: nothing to clean: pen-proj-[0-9a-f]+ has no sandbox home or volumes\n$", clean.Stderr);
        Assert.True(stale.ExitCode == 0, stale.Stderr);
        Assert.EndsWith("pen: nothing stale to clean\n", stale.Stderr);
        foreach (var result in new[] { sign, clean, stale })
            Assert.DoesNotContain(".pen/config.toml", result.Stderr + result.Stdout);
    }

    [Fact]
    public void HomePrintsTheSandboxHome_WithBrokenUserAndProjectConfigs_AndCreatesNothing()
    {
        using var t = new TempDir();
        var home = t.Sub("home");
        File.WriteAllText(Path.Combine(t.Sub("home", ".config", "pen"), "config.toml"), "allow = [\n");
        var project = Git.Repo(t.Sub("proj"));
        Directory.CreateDirectory(Path.Combine(project, ".pen"));
        File.WriteAllText(Path.Combine(project, ".pen", "config.toml"), "docker = \"yes\"\n");
        var key = Project.ComputeKey(project);
        var gitCalls = AddFakeGit(t);

        var result = RunPen(t, home, project, "home");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(Path.Combine(home, ".local", "state", "pen", key, "home") + "\n", result.Stdout);
        Assert.Equal($"pen: ~/.local/state/pen/{key}/home doesn't exist yet: a session here creates it\n",
            result.Stderr);
        // Pen leaves its start dir for ~/.local/state/pen, creating that, but nothing in it is made.
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(home, ".local", "state", "pen")));
        Assert.Equal(["config.toml"], Directory.EnumerateFileSystemEntries(Path.Combine(home, ".config", "pen"))
            .Select(Path.GetFileName));
        Assert.False(File.Exists(gitCalls));
        Assert.False(File.Exists(Path.Combine(t.Path, "bin", "calls")));
    }

    /// <summary>pen home --explain runs at the host tier: with broken user and project configs it says the user
    /// config can't be used, creates nothing, and runs neither Git nor Docker.</summary>
    [Fact]
    public void HomeExplainRunsWithBrokenUserAndProjectConfigs_AndCreatesNothing()
    {
        using var t = new TempDir();
        var home = t.Sub("home");
        File.WriteAllText(Path.Combine(t.Sub("home", ".config", "pen"), "config.toml"), "allow = [\n");
        var project = Git.Repo(t.Sub("proj"));
        Directory.CreateDirectory(Path.Combine(project, ".pen"));
        File.WriteAllText(Path.Combine(project, ".pen", "config.toml"), "docker = \"yes\"\n");
        var key = Project.ComputeKey(project);
        var gitCalls = AddFakeGit(t);

        var result = RunPen(t, home, project, "home", "--explain");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal($"SANDBOX HOME\n  ~/.local/state/pen/{key}/home\n", result.Stdout);
        Assert.Contains("pen: warning: not previewing the next refresh: ~/.config/pen/config.toml can't be used\n",
            result.Stderr);
        Assert.Contains($"pen: ~/.local/state/pen/{key}/home doesn't exist yet", result.Stderr);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(home, ".local", "state", "pen")));
        Assert.Equal(["config.toml"], Directory.EnumerateFileSystemEntries(Path.Combine(home, ".config", "pen"))
            .Select(Path.GetFileName));
        Assert.False(File.Exists(gitCalls));
        Assert.False(File.Exists(Path.Combine(t.Path, "bin", "calls")));
    }

    /// <summary>pen home reset reads the user config, and refuses while it can't be used, changing nothing.
    /// </summary>
    [Fact]
    public void HomeResetRefusesWithBrokenUserConfig()
    {
        using var t = new TempDir();
        var home = t.Sub("home");
        File.WriteAllText(Path.Combine(t.Sub("home", ".config", "pen"), "config.toml"), "allow = [\n");
        var project = Git.Repo(t.Sub("proj"));
        var sandboxHome = Path.Combine(home, ".local", "state", "pen", Project.ComputeKey(project), "home");
        Directory.CreateDirectory(sandboxHome);
        File.WriteAllText(Path.Combine(sandboxHome, ".profile"), "mine\n");

        var result = RunPen(t, home, project, "home", "reset", ".profile");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("pen: error: ~/.config/pen/config.toml", result.Stderr);
        Assert.Equal("mine\n", File.ReadAllText(Path.Combine(sandboxHome, ".profile")));
        Assert.Equal([".profile"], Directory.EnumerateFileSystemEntries(sandboxHome).Select(Path.GetFileName));
        Assert.Equal(["home"], Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(sandboxHome)!)
            .Select(Path.GetFileName));
        Assert.False(File.Exists(Path.Combine(t.Path, "bin", "calls")));
    }

    [Fact]
    public void HomeWarnsOfAGitRepoInTheSandboxHome_WithoutRunningGit()
    {
        using var t = new TempDir();
        var home = t.Sub("home");
        var project = Git.Repo(t.Sub("proj"));
        var sandboxHome = Path.Combine(home, ".local", "state", "pen", Project.ComputeKey(project), "home");
        Directory.CreateDirectory(Path.Combine(sandboxHome, ".claude", "x", ".git"));
        var gitCalls = AddFakeGit(t);

        var result = RunPen(t, home, project, "home");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(sandboxHome + "\n", result.Stdout);
        Assert.StartsWith($"pen: warning: the sandbox home {sandboxHome} has Git repos the agent may have made:\n" +
            "  .claude/x/.git\n", result.Stderr);
        Assert.Equal([".claude"], Directory.EnumerateFileSystemEntries(sandboxHome).Select(Path.GetFileName));
        Assert.False(File.Exists(gitCalls));
    }

    [Fact]
    public void HomeThatIsAFile_PrintsThePathAndNotesItIsNotADirectory()
    {
        using var t = new TempDir();
        var home = t.Sub("home");
        var project = Git.Repo(t.Sub("proj"));
        var key = Project.ComputeKey(project);
        var sandboxHome = Path.Combine(home, ".local", "state", "pen", key, "home");
        Directory.CreateDirectory(Path.GetDirectoryName(sandboxHome)!);
        File.WriteAllText(sandboxHome, "not a dir\n");

        var result = RunPen(t, home, project, "home");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal(sandboxHome + "\n", result.Stdout);
        Assert.Equal($"pen: ~/.local/state/pen/{key}/home isn't a directory, so nothing was checked: move it " +
            "aside, and the next session creates an empty home\n", result.Stderr);
        Assert.Equal("not a dir\n", File.ReadAllText(sandboxHome));
    }

    [Fact]
    public void HomeOutsideTheRepoRoot_IsRefused_AsOtherProjectCommandsAre()
    {
        using var t = new TempDir();
        var home = t.Sub("home");
        var project = Git.Repo(t.Sub("proj"));

        var result = RunPen(t, home, t.Sub("proj", "sub"), "home");

        Assert.Equal(1, result.ExitCode);
        Assert.Empty(result.Stdout);
        Assert.Equal($"pen: error: {project}/sub is inside the git repo at {project}: run pen from the repo root\n",
            result.Stderr);
    }

    [Fact]
    public void WorktreeList_WithBrokenUserAndProjectConfigs_ListsFromALinkedWorktree_RunningNoGit()
    {
        using var t = new TempDir();
        var home = t.Sub("home");
        File.WriteAllText(Path.Combine(t.Sub("home", ".config", "pen"), "config.toml"), "allow = [\n");
        var project = Git.Repo(t.Sub("proj"));
        var feature = Path.Combine(t.Path, "feature");
        Git.Run(project, "worktree", "add", "-q", "-b", "feature", feature);
        Directory.CreateDirectory(Path.Combine(feature, ".pen"));
        File.WriteAllText(Path.Combine(feature, ".pen", "config.toml"), "docker = \"yes\"\n");
        var gitCalls = AddFakeGit(t);

        var result = RunPen(t, home, feature, "worktree", "list");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Equal($"PATH\tBRANCH\tSTATE\n{project}\tmain\tidle\n{feature}\tfeature\tidle\n", result.Stdout);
        Assert.Empty(result.Stderr);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(home, ".local", "state", "pen")));
        Assert.Equal(["config.toml"], Directory.EnumerateFileSystemEntries(Path.Combine(home, ".config", "pen"))
            .Select(Path.GetFileName));
        Assert.False(File.Exists(gitCalls));
        Assert.False(File.Exists(Path.Combine(t.Path, "bin", "calls")));
    }

    [Fact]
    public void WorktreeAdd_WithBrokenUserAndProjectConfigs_AddsTheWorktree_WithNoSessionToPause()
    {
        using var t = new TempDir();
        var home = t.Sub("home");
        File.WriteAllText(Path.Combine(t.Sub("home", ".config", "pen"), "config.toml"), "allow = [\n");
        var project = Git.Repo(t.Sub("proj"));
        Directory.CreateDirectory(Path.Combine(project, ".pen"));
        File.WriteAllText(Path.Combine(project, ".pen", "config.toml"), "docker = \"yes\"\n");
        var feature = Path.Combine(t.Path, "proj-feature");

        var result = RunPen(t, home, project, "worktree", "add", "-b", "feature", "../proj-feature");

        Assert.True(result.ExitCode == 0, result.Stderr);
        Assert.Contains($"pen: created the worktree {feature}; to start a session there: cd '{feature}' && pen claude\n",
            result.Stderr);
        Assert.Equal("feature\n", Git.Run(feature, "branch", "--show-current"));
        Assert.False(File.Exists(Path.Combine(t.Path, "bin", "calls")), "no session, so no docker call");
    }

    /// <summary>Puts a git first on pen's PATH that only records that it ran.</summary>
    /// <returns>The file it records its calls in, which exists only once it has run.</returns>
    private static string AddFakeGit(TempDir t)
    {
        var git = Path.Combine(t.Sub("bin"), "git");
        File.WriteAllText(git, "#!/bin/sh\nprintf '%s\\n' \"$*\" >> \"$(dirname -- \"$0\")/git-calls\"\nexit 1\n");
        File.SetUnixFileMode(git, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return Path.Combine(t.Path, "bin", "git-calls");
    }

    private sealed record PenResult(int ExitCode, string Stdout, string Stderr);

    /// <summary>
    /// Runs pen with <paramref name="args"/> in <paramref name="dir"/>, stdin from /dev/null, HOME at
    /// <paramref name="home"/> (unset when null) and the fake docker first on PATH.
    /// </summary>
    private static PenResult RunPen(TempDir t, string? home, string dir, params string[] args)
    {
        var bin = t.Sub("bin");
        var docker = Path.Combine(bin, "docker");
        if (!File.Exists(docker))
        {
            File.WriteAllText(docker, FakeDocker);
            File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var startInfo = Proc.CreateStartInfo("/bin/sh", ["-c", "exec \"$0\" \"$@\" </dev/null", PenPath, .. args]);
        startInfo.WorkingDirectory = dir;
        if (home is null)
            startInfo.Environment.Remove("HOME");
        else
            startInfo.Environment["HOME"] = home;
        startInfo.Environment["PATH"] = bin + ":" + Environment.GetEnvironmentVariable("PATH");
        startInfo.Environment.Remove("NUGET_PACKAGES");
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        var result = Proc.CaptureBytes(startInfo, timeout: TimeSpan.FromSeconds(60));
        Assert.True(result.End != CaptureEnd.TimedOut, $"pen {string.Join(' ', args)} didn't finish in 60 s");
        return new(result.ExitCode, Encoding.UTF8.GetString(result.Stdout), Encoding.UTF8.GetString(result.Stderr));
    }
}
