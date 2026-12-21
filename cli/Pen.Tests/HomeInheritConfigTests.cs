using Pen.Homes;

namespace Pen.Tests;

/// <summary>[home].inherit: which paths under the user's home every sandbox home inherits, from user config alone.
/// </summary>
public class HomeInheritConfigTests
{
    private const string UserFile = "~/.config/pen/config.toml";
    private const string ProjFile = ".pen/config.toml";

    private static UserConfiguration User(string text) => ConfigParser.ParseUser(text, UserFile, RecipeCatalog.Embedded);

    private static ProjectConfiguration Proj(string text) => ConfigParser.ParseProject(text, ProjFile, RecipeCatalog.Embedded);

    private static string Error(Func<object> f) => Assert.Throws<PenException>(() => f()).Message;

    private static string Inherit(params string[] paths) =>
        "[home]\ninherit = [" + string.Join(", ", paths.Select(p => "'" + p + "'")) + "]\n";

    [Fact]
    public void UserConfigTakesLiteralPaths_InFileOrder_ADirectoryByItsSlash()
    {
        var config = User(Inherit(".codex/AGENTS.md", ".claude/skills/", ".pi/agent/skills/", ".bashrc", ".config/"));
        Assert.Equal(
            [(".codex/AGENTS.md", false), (".claude/skills", true), (".pi/agent/skills", true), (".bashrc", false), (".config", true)],
            config.HomeInherit.Select(s => (s.Path, s.IsDirectory)));
        Assert.Equal(".claude/skills/", config.HomeInherit[1].Text);
        Assert.Throws<NotSupportedException>(() => ((ICollection<HomeSelection>)config.HomeInherit).Clear());
    }

    [Fact]
    public void InheritDefaultsToEmpty()
    {
        Assert.Empty(User("").HomeInherit);
        Assert.Empty(User("[home]\n").HomeInherit);
        Assert.Empty(User("[home]\ninherit = []\n").HomeInherit);
        Assert.Empty(UserConfiguration.Empty.HomeInherit);
    }

    [Fact]
    public void TheDottedFormIsTheSameTable()
    {
        Assert.Equal([".bashrc"], User("home.inherit = [\".bashrc\"]\n").HomeInherit.Select(s => s.Path));
    }

    [Theory]
    [InlineData("[home]\ninherit = [\".bashrc\"]\n")]
    [InlineData("home.inherit = [\".bashrc\"]\n")]
    [InlineData("[home]\n")]
    [InlineData("[home]\ninherit = []\n")]
    public void AProjectFileCantHoldIt_InAnyForm(string text)
    {
        Assert.Equal($"{ProjFile}: \"home\" belongs in {UserFile}: only your own config picks files from your home",
            Error(() => Proj(text)));
    }

    [Theory]
    [InlineData("home = 1", "home must be a table ([home])")]
    [InlineData("[home]\nexclude = []", "unknown key \"home.exclude\"")]
    [InlineData("[home]\ninherit = \".bashrc\"", "home.inherit must be a list of paths")]
    [InlineData("[home]\ninherit = [1]", "home.inherit: 1 isn't a path (put it in quotes)")]
    [InlineData("[home]\ninherit = [\"\"]", "home.inherit: \"\": a path can't be empty")]
    [InlineData("[home]\ninherit = [\"/\"]", "home.inherit: \"/\": a path must be relative to your home, not absolute")]
    [InlineData("[home]\ninherit = [\"/etc/hosts\"]", "a path must be relative to your home, not absolute")]
    [InlineData("[home]\ninherit = [\"~/.bashrc\"]", "home.inherit: \"~/.bashrc\": a path is relative to your home already, so leave out the ~")]
    [InlineData("[home]\ninherit = [\"~\"]", "leave out the ~")]
    [InlineData("[home]\ninherit = [\".\"]", "a path can't have . or .. segments")]
    [InlineData("[home]\ninherit = [\"./\"]", "a path can't have . or .. segments")]
    [InlineData("[home]\ninherit = [\"./.bashrc\"]", "a path can't have . or .. segments")]
    [InlineData("[home]\ninherit = [\".claude/../.ssh\"]", "a path can't have . or .. segments")]
    [InlineData("[home]\ninherit = [\"..\"]", "a path can't have . or .. segments")]
    [InlineData("[home]\ninherit = [\".claude//skills\"]", "a path can't have an empty segment (//)")]
    [InlineData("[home]\ninherit = [\".claude/skills//\"]", "a path can't have an empty segment (//)")]
    [InlineData("[home]\ninherit = [\"a\\\\b\"]", "*, ?, [, ] and \\ aren't supported: inherit takes literal paths")]
    [InlineData("[home]\ninherit = [\".claude/*\"]", "inherit takes literal paths, without wildcards")]
    [InlineData("[home]\ninherit = [\"a\\u0000b\"]", "a path can't contain a control character")]
    [InlineData("[home]\ninherit = [\"a\\nb\"]", "a path can't contain a control character")]
    [InlineData("[home]\ninherit = [\" .bashrc\"]", "a path can't start or end with a space")]
    public void InvalidEntriesAreRefused(string text, string expected)
    {
        var message = Error(() => User(text));
        Assert.StartsWith($"{UserFile}: ", message);
        Assert.Contains(expected, message);
    }

    [Fact]
    public void ALongPathIsRefused()
    {
        Assert.Contains($"a path can't be longer than {HomePath.MaxLength} characters",
            Error(() => User(Inherit(new string('a', HomePath.MaxLength + 1)))));
        Assert.Single(User(Inherit(new string('a', HomePath.MaxLength))).HomeInherit);
    }

    [Theory]
    [InlineData(".bashrc", ".bashrc", "home.inherit: \".bashrc\" is listed twice")]
    [InlineData(".claude/", ".claude", "home.inherit: \".claude/\" and \".claude\" name the same path")]
    [InlineData(".bashrc", ".BashRC", "home.inherit: \".bashrc\" and \".BashRC\" are the same path where the file system ignores case")]
    [InlineData(".claude/", ".claude/skills/", "home.inherit: \".claude/skills/\" is inside \".claude/\", which selects it already")]
    [InlineData(".claude/skills/", ".claude/", "home.inherit: \".claude/skills/\" is inside \".claude/\", which selects it already")]
    [InlineData(".claude", ".claude/CLAUDE.md", "is inside \".claude\"")]
    [InlineData(".Claude/", ".claude/skills/", "home.inherit: \".claude/skills/\" is inside \".Claude/\"")]
    [InlineData(".config/", ".local/", null)]
    [InlineData(".claude", ".claude-extra/", null)]
    [InlineData(".claude/skills/", ".claude/skills-old/", null)]
    [InlineData(".strasse", ".STRA\u1E9EE", "are the same path where the file system ignores case")]
    [InlineData(".offline/", ".o\uFB04ine/x", "is inside \".offline/\"")]
    [InlineData(".\uFB06/", ".st", "are the same path where the file system ignores case")]
    [InlineData(".\uFB00/", ".ff", "are the same path where the file system ignores case")]
    [InlineData(".\uFB02/", ".fl", "are the same path where the file system ignores case")]
    [InlineData(".\uFB03/", ".ffi", "are the same path where the file system ignores case")]
    public void DuplicatesAndOverlapsAreRefused_IgnoringCase(string first, string second, string? expected)
    {
        var text = Inherit(first, second);
        if (expected is null)
        {
            Assert.Equal(2, User(text).HomeInherit.Count);
            return;
        }
        var message = Error(() => User(text));
        Assert.StartsWith($"{UserFile}: home.inherit: ", message);
        Assert.Contains(expected, message);
    }

    /// <summary>The paths no sandbox home inherits, as Pen promises them, apart from any .git.</summary>
    private static readonly string[] PromisedExclusions =
    [
        ".docker/", ".claude/.credentials.json", ".codex/auth.json", ".local/share/opencode/auth.json",
        ".pi/agent/auth.json", ".config/gh/", ".ssh/", ".gnupg/", ".aws/", ".netrc",
        ".config/pen/", ".local/state/pen/", ".cache/pen/",
    ];

    [Fact]
    public void TheExclusionsAreExactlyThePromisedOnes()
    {
        Assert.Equal(PromisedExclusions.Order(StringComparer.Ordinal),
            HomeExclusions.All.Select(e => e.Shown).Order(StringComparer.Ordinal));
        Assert.Equal(".git", HomeExclusions.GitEntry.Path);
        Assert.False(HomeExclusions.GitEntry.IsDirectory);
    }

    public static TheoryData<string> Excluded() => [.. PromisedExclusions.Select(e => e.TrimEnd('/'))];

    [Theory]
    [MemberData(nameof(Excluded))]
    public void EachExcludedPath_ItselfAsAFileOrADirectory_OrInsideIt_OrInAnotherCase_IsRefused(string path)
    {
        foreach (var form in new[] { path, path + "/", path + "/inside", path + "/a/b/", path.ToUpperInvariant() })
        {
            var message = Error(() => User(Inherit(form)));
            Assert.Contains($"home.inherit: \"{form}\": {path}", message);
            Assert.Contains(", so Pen never copies it into a sandbox home", message);
        }
    }

    [Theory]
    [InlineData(".git")]
    [InlineData(".git/")]
    [InlineData(".GIT/config")]
    [InlineData(".claude/skills/review/.git")]
    [InlineData(".claude/skills/review/.Git/hooks/")]
    public void AnyGitComponentIsRefused(string path)
    {
        Assert.Equal($"{UserFile}: home.inherit: \"{path}\": .git is a repo's, and its config can hold tokens, so Pen never copies it into a sandbox home",
            Error(() => User(Inherit(path))));
    }

    [Theory]
    [InlineData(".ssh/id_ed25519", ".ssh/ holds SSH keys")]
    [InlineData(".docker/config.json", ".docker/ holds Docker's logins and state")]
    [InlineData(".config/gh/hosts.yml", ".config/gh/ holds the GitHub CLI's login")]
    [InlineData(".config/pen/config.toml", ".config/pen/ is Pen's own config")]
    [InlineData(".local/state/pen/", ".local/state/pen/ is Pen's own state")]
    [InlineData(".cache/pen/nuget/", ".cache/pen/ is Pen's own cache")]
    [InlineData(".claude/.credentials.json", ".claude/.credentials.json holds Claude Code's login")]
    [InlineData(".netrc", ".netrc holds passwords")]
    // ſ upper-cases to S, and the Kelvin sign lower-cases to k: a home that folds names may take either for the ASCII.
    [InlineData(".\u017Fsh/", ".ssh/ holds SSH keys")]
    [InlineData(".doc\u212Aer/", ".docker/ holds")]
    // Full case folding, as APFS folds names: ß and ẞ as ss, the Latin ligatures as their letters.
    [InlineData(".\u00DFh/", ".ssh/ holds SSH keys")]
    [InlineData(".\u1E9Eh/", ".ssh/ holds SSH keys")]
    [InlineData(".con\uFB01g/gh/", ".config/gh/ holds the GitHub CLI's login")]
    [InlineData(".con\uFB01g/pen/", ".config/pen/ is Pen's own config")]
    [InlineData(".local/\uFB06ate/pen/", ".local/state/pen/ is Pen's own state")]
    [InlineData(".local/\uFB05ate/pen/", ".local/state/pen/ is Pen's own state")]
    public void TheRefusalSaysWhy(string path, string expected)
    {
        Assert.Contains($"\"{path}\": {expected}", Error(() => User(Inherit(path))));
    }

    [Theory]
    [InlineData(".config/")]
    [InlineData(".claude/")]
    [InlineData(".local/")]
    [InlineData(".local/share/")]
    [InlineData(".local/state/")]
    [InlineData(".cache/")]
    [InlineData(".codex/")]
    [InlineData(".pi/agent/")]
    [InlineData(".claude/.credentials.json.bak")]
    [InlineData(".sshrc")]
    [InlineData(".config/pen-other/")]
    [InlineData(".gitconfig")]
    [InlineData(".github/")]
    public void ABroaderPathOrANeighbour_IsAccepted(string path)
    {
        Assert.Equal(path.TrimEnd('/'), Assert.Single(User(Inherit(path)).HomeInherit).Path);
    }

    [Fact]
    public void PensOwnExclusionsAreWhereHostEnvPutsThem()
    {
        using var t = new TempDir();
        var host = t.Host();
        string Under(string path) => Path.Combine(host.Home, path);
        var paths = HomeExclusions.All.Select(e => e.Path).ToHashSet();
        Assert.Contains(Path.GetRelativePath(host.Home, host.ConfigDir), paths);
        Assert.Contains(Path.GetRelativePath(host.Home, host.StateRoot), paths);
        Assert.Contains(Path.GetRelativePath(host.Home, host.CacheRoot), paths);
        Assert.Equal(host.SeedDir, Under(".config/pen/home"));
        Assert.NotNull(HomeExclusions.Find(Path.GetRelativePath(host.Home, host.GetSandboxHomeDir("key"))));
        Assert.NotNull(HomeExclusions.Find(Path.GetRelativePath(host.Home, host.NuGetCacheDir)));
        Assert.NotNull(HomeExclusions.Find(Path.GetRelativePath(host.Home, host.DefaultsDir)));
    }

    [Fact]
    public void FindLeavesOutABroaderPath_AndCatchesWhatsBelowIt()
    {
        Assert.Null(HomeExclusions.Find(".config"));
        Assert.Null(HomeExclusions.Find(".claude"));
        Assert.Equal(".config/gh", HomeExclusions.Find(".config/gh/hosts.yml")?.Path);
        Assert.Equal(".claude/.credentials.json", HomeExclusions.Find(".claude/.credentials.json")?.Path);
        Assert.Same(HomeExclusions.GitEntry, HomeExclusions.Find(".claude/skills/x/.git/config"));
    }

    [Fact]
    public void InvalidInheritMakesTheUserConfigInvalid()
    {
        using var t = new TempDir();
        var dir = t.Sub("config");
        File.WriteAllText(Path.Combine(dir, ConfigLoader.FileName), Inherit(".ssh/"));
        var message = Assert.Throws<PenException>(() => ConfigLoader.LoadUser(dir, "~/.config/pen", RecipeCatalog.Embedded)).Message;
        Assert.StartsWith($"{UserFile}: home.inherit: \".ssh/\"", message);
    }
}

/// <summary>A project whose other requests were approved still can't name [home].</summary>
[Collection(nameof(LockAndProcessTests))] // it starts git, whose forks briefly hold others' flocks
public class HomeInheritTrustTests
{
    [Fact]
    public void AnApprovedProjectConfig_ThatNamesHome_IsStillRefused()
    {
        using var t = new TempDir();
        var host = t.Host();
        var repo = Git.Repo(t.Sub("repo"));
        var project = Project.Resolve(repo, host);
        ProjectRuntime.EnsureRuntimeDir(host, project);
        Directory.CreateDirectory(project.PenDir);
        var user = ConfigParser.ParseUser("", "u", RecipeCatalog.Embedded);

        File.WriteAllText(project.ProjectConfigPath, "allow = [\"ok.example\"]\n");
        var gate = new TrustGate(ProjectContext.Load(host, project, user, RecipeCatalog.Embedded),
            new Answers(TextReader.Null, IsTerminal: false), RecipeCatalog.Embedded, TimeProvider.System);
        var store = TrustStore.For(host, project).Approve(gate.FindUnapproved(TrustStore.For(host, project), []));
        Assert.True(store.CoversDomain("ok.example"));

        File.WriteAllText(project.ProjectConfigPath, "allow = [\"ok.example\"]\n[home]\ninherit = [\".bashrc\"]\n");
        var message = Assert.Throws<PenException>(() => ProjectContext.Load(host, project, user, RecipeCatalog.Embedded)).Message;
        Assert.StartsWith(".pen/config.toml: \"home\" belongs in ~/.config/pen/config.toml", message);
    }
}
