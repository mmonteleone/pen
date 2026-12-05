using System.Text;

namespace Pen.Tests;

/// <summary>
/// Reading the filter drivers and hooks git config -z lists, and the HostGit that turns them off, against real Git:
/// drivers and hooks whose names have "=" or dots in them or odd case, ones configured only for a branch, and hooks
/// from config in every call.
/// </summary>
public sealed class ConfigProgramsTests : IDisposable
{
    private static readonly Dictionary<string, string> NoUserConfig = new()
    {
        ["GIT_CONFIG_GLOBAL"] = "/dev/null",
        ["GIT_CONFIG_NOSYSTEM"] = "1",
    };

    private readonly TempDir _t = new();

    public void Dispose() => _t.Dispose();

    private static byte[] Z(params string[] entries) => Encoding.UTF8.GetBytes(string.Concat(entries.Select(e => e + "\0")));

    [Fact]
    public void Parse_TakesTheSubsectionBetweenTheFirstAndLastDot_AndKeysWithoutValues()
    {
        var programs = ConfigPrograms.Parse(Z(
            "filter.lfs.smudge\ngit-lfs smudge -- %f",
            "filter.lfs.process\ngit-lfs filter-process",
            "filter.lfs.required\ntrue",
            "filter.a=b.smudge\nsh -c \"x\ny\"",
            "filter.only.ob.clean\ncat",
            "filter.nov.required",
            "FILTER.Up.smudge\nx",
            "filter.solo\nno subsection",
            "hook.evil.command\necho hi",
            "hook.evil.event\npost-checkout",
            "hook.reference-transaction.enabled\ntrue",
            "hook.jobs\n4"));

        Assert.Equal(["lfs", "a=b", "only.ob", "nov", "Up"], programs.FilterDrivers);
        Assert.Equal(["evil", "reference-transaction"], programs.Hooks);
    }

    [Fact]
    public void Parse_KeepsAHooksNameWhole_WithDotsAnEqualsSignOrItsCase()
    {
        var programs = ConfigPrograms.Parse(Z(
            "hook.a=b.command\nx", "hook.dot.ted.event\npre-commit", "HOOK.Evil.command\nx", "hook.evil.enabled\nfalse",
            "hook.a=b.event\npost-commit"));

        Assert.Empty(programs.FilterDrivers);
        Assert.Equal(["a=b", "dot.ted", "Evil", "evil"], programs.Hooks);
    }

    [Fact]
    public void Parse_OfNothing_IsNone_AndAnEntryWithoutItsNulOrNotUtf8IsRefused()
    {
        Assert.Equal(ConfigPrograms.None.FilterDrivers, ConfigPrograms.Parse([]).FilterDrivers);
        Assert.Empty(ConfigPrograms.Parse([]).Hooks);
        Assert.Contains("part way", Assert.Throws<PenException>(() =>
            ConfigPrograms.Parse(Encoding.UTF8.GetBytes("filter.a.smudge\nx"))).Message);
        byte[] bad = [.. "filter."u8, 0xff, .. ".smudge\nx"u8, 0];
        Assert.Contains("isn't valid UTF-8", Assert.Throws<PenException>(() => ConfigPrograms.Parse(bad)).Message);
        byte[] badHook = [.. "Hook."u8, 0xff, .. ".command\nx"u8, 0];
        Assert.Contains("isn't valid UTF-8", Assert.Throws<PenException>(() => ConfigPrograms.Parse(badHook)).Message);
        // Another section's key isn't decoded: it names no program here.
        byte[] elsewhere = [.. "branch."u8, 0xff, .. ".merge\nx"u8, 0, .. "hook.ok.event\npre-commit"u8, 0];
        Assert.Equal(["ok"], ConfigPrograms.Parse(elsewhere).Hooks);
    }

    [Fact]
    public void Overrides_EmptyEveryDriversCommands_AndDisableEveryHookEventAndHook_NamesKeptWhole()
    {
        var programs = new ConfigPrograms(["a=b", "only.ob"], ["evil", "reference-transaction", "a=b", "dot.ted", "Evil"]);

        Assert.Equal(
        [
            new("filter.a=b.clean", ""), new("filter.a=b.smudge", ""), new("filter.a=b.process", ""),
            new("filter.a=b.required", "false"),
            new("filter.only.ob.clean", ""), new("filter.only.ob.smudge", ""), new("filter.only.ob.process", ""),
            new("filter.only.ob.required", "false"),
            .. ConfigPrograms.HookEvents.Select(e => new KeyValuePair<string, string>($"hook.{e}.enabled", "false")),
            new("hook.evil.enabled", "false"), new("hook.a=b.enabled", "false"), new("hook.dot.ted.enabled", "false"),
            new KeyValuePair<string, string>("hook.Evil.enabled", "false"),
        ], programs.Overrides);
        Assert.Equal(ConfigPrograms.HookEvents.Count, ConfigPrograms.None.Overrides.Count);
        Assert.Contains("reference-transaction", ConfigPrograms.HookEvents);
        Assert.Contains("post-checkout", ConfigPrograms.HookEvents);
        Assert.Contains("post-index-change", ConfigPrograms.HookEvents);
    }

    /// <summary>Every event Pen switches off is one this machine's Git knows: git hook list refuses any other.</summary>
    [Fact]
    public void EveryHookEvent_IsKnownToGit()
    {
        GitFeatures.SkipUnlessGit(2, 54, "have git hook list");
        var repo = Git.Repo(_t.Sub("repo"));
        foreach (var hookEvent in ConfigPrograms.HookEvents)
        {
            var listed = new HostGit(repo, [], NoUserConfig).Run("hook", "list", hookEvent);
            Assert.DoesNotContain("unknown hook event", listed.Stderr);
        }
        Assert.Contains("unknown hook event", new HostGit(repo, [], NoUserConfig).Run("hook", "list", "no-such-event").Stderr);
    }

    [Fact]
    public void WithoutFilters_AddsTheCheckoutSettings_AndPlainHostGitDoesnt()
    {
        var plain = new HostGit("/r");
        Assert.Equal(["-C", "/r", .. HostGit.Overrides, "status"], plain.BuildArgs(["status"]));
        Assert.Equal(["-C", "/r", .. HostGit.Overrides, .. HostGit.CheckoutSettings, "-c", "x.y=z", "status"],
            plain.WithoutFilters([]).WithConfig(["-c", "x.y=z"]).BuildArgs(["status"]));
        Assert.Contains("branch.autoSetupMerge=false", HostGit.CheckoutSettings);
        Assert.Contains("submodule.recurse=false", HostGit.CheckoutSettings);
        Assert.Contains("worktree.useRelativePaths=false", HostGit.CheckoutSettings);
    }

    /// <summary>
    /// A repo whose .txt, .dat and .lfs files go through drivers named "a=b", "only.ob" (configured only for
    /// branches named ob*, through includeIf) and "lfs", each writing a marker when it runs, and a hook from config that
    /// writes one on every ref update.
    /// </summary>
    private (string Repo, string Markers) RepoWithPrograms()
    {
        var markers = _t.Sub("markers");
        var repo = Git.Repo(_t.Sub("repo"));
        File.WriteAllText(Path.Combine(repo, ".gitattributes"), "*.txt filter=a=b\n*.dat filter=only.ob\n*.lfs filter=lfs\n");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a\n");
        File.WriteAllText(Path.Combine(repo, "b.dat"), "b\n");
        File.WriteAllText(Path.Combine(repo, "c.lfs"), "version https://git-lfs.github.com/spec/v1\noid sha256:00\nsize 1\n");
        Git.Run(repo, "add", "-A");
        Git.Run(repo, "commit", "-qm", "files");
        string Smudge(string name) => $"sh -c 'echo {name} >> {markers}/{name}; cat'";
        File.AppendAllText(Path.Combine(repo, ".git", "config"),
            $"[filter \"a=b\"]\n\tsmudge = \"{Smudge("ab")}\"\n\trequired = true\n" +
            $"[filter \"lfs\"]\n\tsmudge = \"{Smudge("lfs")}\"\n" +
            "[includeIf \"onbranch:ob*\"]\n\tpath = ob.inc\n" +
            $"[hook \"evil\"]\n\tcommand = \"echo hook >> {markers}/hook\"\n\tevent = reference-transaction\n" +
            "\tevent = post-checkout\n");
        File.WriteAllText(Path.Combine(repo, ".git", "ob.inc"), $"[filter \"only.ob\"]\n\tsmudge = \"{Smudge("ob")}\"\n");
        return (repo, markers);
    }

    [Fact]
    public void FindFilterDrivers_ReadsTheNewWorktreesOwnConfig_IncludingOneOnlyForItsBranch()
    {
        var (repo, _) = RepoWithPrograms();
        var plain = Path.Combine(_t.Path, "plain");
        var ob = Path.Combine(_t.Path, "ob");
        Git.Run(repo, "-c", "core.hooksPath=/dev/null", "-c", "hook.evil.enabled=false", "worktree", "add", "-q",
            "--no-checkout", "--detach", plain);
        Git.Run(repo, "-c", "core.hooksPath=/dev/null", "-c", "hook.evil.enabled=false", "worktree", "add", "-q",
            "--no-checkout", "-b", "ob", ob);

        var inPlain = new HostGit(plain, [], NoUserConfig).FindFilterDrivers();
        var inOb = new HostGit(ob, [], NoUserConfig).FindFilterDrivers();

        Assert.Equal(["a=b", "lfs"], inPlain);
        Assert.Equal(["a=b", "lfs", "only.ob"], inOb);
        Assert.Empty(new HostGit(Git.Repo(_t.Sub("unconfigured")), [], NoUserConfig).FindFilterDrivers());
    }

    [Fact]
    public void WithoutFilters_ChecksOutWithNoDriverOrConfigHookRunning_AndPlainGitWouldRunThemAll()
    {
        GitFeatures.SkipUnlessGit(2, 54, "run hooks named in config");
        var (repo, markers) = RepoWithPrograms();
        var ob = Path.Combine(_t.Path, "ob");
        var outside = new Dictionary<string, string>(NoUserConfig) { ["GIT_CONFIG_PARAMETERS"] = "'hook.evil.enabled'='true'" };
        var main = new HostGit(repo, [], outside);
        Assert.True(main.WithoutFilters(main.FindFilterDrivers())
            .Run("worktree", "add", "--no-checkout", "--no-track", "-b", "ob", "--end-of-options", ob).Ok);
        var git = new HostGit(ob, [], outside);

        var result = git.WithoutFilters(git.FindFilterDrivers()).Run("reset", "--hard", "--no-recurse-submodules");

        Assert.True(result.Ok, result.Stderr);
        Assert.Empty(Directory.EnumerateFileSystemEntries(markers));
        Assert.Equal("b\n", File.ReadAllText(Path.Combine(ob, "b.dat")));
        Assert.StartsWith("version https://git-lfs", File.ReadAllText(Path.Combine(ob, "c.lfs")));

        // The control: the same checkout with plain git runs every one of them.
        Git.Run(repo, "worktree", "add", "-q", "-b", "ob2", Path.Combine(_t.Path, "control"));
        Assert.Equal(["ab", "hook", "lfs", "ob"],
            Directory.EnumerateFiles(markers).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    // ---- Hooks in config, off in every HostGit call ----

    /// <summary>Config for a hook named <paramref name="name"/> that writes a marker named after it on many events.</summary>
    private static string ConfigHook(string name, string markers, string file) =>
        $"[hook \"{name}\"]\n\tcommand = \"echo ran >> {markers}/{file}\"\n\tevent = reference-transaction\n" +
        "\tevent = post-checkout\n\tevent = post-index-change\n\tevent = post-commit\n\tevent = pre-commit\n";

    /// <summary>Runs git with no Pen overrides, as a user's host Git would, in <paramref name="repo"/>.</summary>
    private static void PlainGit(string repo, IReadOnlyDictionary<string, string> env, params string[] args)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo("git", ["-C", repo, .. args])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var (name, value) in env)
            startInfo.Environment[name] = value;
        var result = System.Diagnostics.Process.RunAndCaptureText(startInfo);
        Assert.True(result.ExitStatus.ExitCode == 0, result.StandardError);
    }

    private static string[] Ran(string markers) =>
        [.. Directory.EnumerateFiles(markers).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal)];

    /// <summary>
    /// A repo whose config, an include for its branch and the global config name hooks (oddly named, and one making
    /// reference-transaction's switch a hook's own), and the environment for a HostGit that reads that global config.
    /// </summary>
    private (string Repo, string Markers, Dictionary<string, string> Env) RepoWithConfigHooks()
    {
        var markers = _t.Sub("markers");
        var repo = Git.Repo(_t.Sub("repo"));
        var global = Path.Combine(_t.Path, "global.gitconfig");
        File.WriteAllText(global, ConfigHook("global", markers, "global"));
        File.AppendAllText(Path.Combine(repo, ".git", "config"),
            ConfigHook("evil", markers, "evil") + ConfigHook("a=b", markers, "ab") +
            ConfigHook("dot.ted", markers, "dotted") + ConfigHook("Evil", markers, "upper") +
            "[hook \"reference-transaction\"]\n\tparallel = true\n" +
            "[includeIf \"onbranch:main\"]\n\tpath = main.inc\n");
        File.WriteAllText(Path.Combine(repo, ".git", "main.inc"), ConfigHook("branchy", markers, "branchy"));
        var env = new Dictionary<string, string>
        {
            ["GIT_CONFIG_GLOBAL"] = global,
            ["GIT_CONFIG_NOSYSTEM"] = "1",
            // commit-tree needs an identity, which a CI runner's empty global config doesn't give.
            ["GIT_AUTHOR_NAME"] = "t",
            ["GIT_AUTHOR_EMAIL"] = "t@example.invalid",
            ["GIT_COMMITTER_NAME"] = "t",
            ["GIT_COMMITTER_EMAIL"] = "t@example.invalid",
        };
        return (repo, markers, env);
    }

    [Fact]
    public void EveryCall_RunsNoHookFromConfig_HoweverNamedOrWhereverConfigured_AndPlainGitRunsThemAll()
    {
        GitFeatures.SkipUnlessGit(2, 54, "run hooks named in config");
        var (repo, markers, env) = RepoWithConfigHooks();
        var trace = Path.Combine(_t.Path, "trace");
        var git = new HostGit(repo, [], new Dictionary<string, string>(env) { ["GIT_TRACE"] = trace });
        var head = git.ReadOutput("rev-parse", "HEAD");

        git.ReadOutput("update-ref", "refs/heads/a", head);
        git.WithConfig(["-c", "x.y=z"]).ReadOutput("update-ref", "refs/heads/b", head);
        git.ReadOutput("status");
        git.ReadOutput("commit-tree", "-m", "c", head + "^{tree}");
        Assert.True(git.WithoutFilters(git.FindFilterDrivers()).Run("reset", "--hard", "--no-recurse-submodules").Ok);
        Assert.True(git.WithoutFilters([]).Run("worktree", "add", "--no-checkout", "--detach", "--end-of-options",
            Path.Combine(_t.Path, "wt")).Ok);
        Assert.Null(git.ReadGlobalValue("no.such"));

        Assert.Empty(Ran(markers));
        var traced = File.ReadAllText(trace);
        Assert.Contains("built-in: git update-ref", traced);
        Assert.DoesNotContain("echo ran", traced);

        // The control: the user's own Git runs every one of them.
        PlainGit(repo, env, "update-ref", "refs/heads/control", head);
        Assert.Equal(["ab", "branchy", "dotted", "evil", "global", "upper"], Ran(markers));
    }

    [Fact]
    public void TheHooksAreListedForEachCall_SoOneAddedAfterAnEarlierCallIsOffToo()
    {
        GitFeatures.SkipUnlessGit(2, 54, "run hooks named in config");
        var markers = _t.Sub("markers");
        var repo = Git.Repo(_t.Sub("repo"));
        var git = new HostGit(repo, [], NoUserConfig);
        var head = git.ReadOutput("rev-parse", "HEAD");
        git.ReadOutput("update-ref", "refs/heads/a", head);
        // Planted after that call, with the event's switch made a hook's own, so only its name turns it off.
        File.AppendAllText(Path.Combine(repo, ".git", "config"),
            "[hook \"reference-transaction\"]\n\tparallel = true\n" + ConfigHook("late", markers, "late"));

        git.ReadOutput("update-ref", "refs/heads/b", head);

        Assert.Empty(Ran(markers));
        PlainGit(repo, NoUserConfig, "-c", "hook.reference-transaction.enabled=false", "update-ref", "refs/heads/c", head);
        Assert.Equal(["late"], Ran(markers));
    }

    [Fact]
    public void WithHooksOff_TurnsOffHooksNamedOnlyInTheConfigOfAnotherDirThatAChildReads()
    {
        GitFeatures.SkipUnlessGit(2, 54, "run hooks named in config");
        var markers = _t.Sub("markers");
        var repo = Git.Repo(_t.Sub("repo"));
        File.WriteAllText(Path.Combine(repo, "f"), "committed\n");
        Git.Run(repo, "add", "f");
        Git.Run(repo, "commit", "-qm", "f");
        Git.Run(repo, "config", "extensions.worktreeConfig", "true");
        var wt = Path.Combine(_t.Path, "wt");
        Git.Run(repo, "worktree", "add", "-q", "--detach", wt);
        // Only the worktree's own config names it, and makes post-index-change's switch a hook's own, so only its name
        // turns it off. git worktree remove checks the worktree with a git status there, which refreshes the index.
        File.WriteAllText(Path.Combine(repo, ".git", "worktrees", "wt", "config.worktree"),
            ConfigHook("evil", markers, "evil") + "[hook \"post-index-change\"]\n\tparallel = true\n");
        File.WriteAllText(Path.Combine(wt, "untracked"), "so Git refuses to remove it\n");
        var main = new HostGit(repo, [], NoUserConfig);
        string[] remove = ["worktree", "remove", "--end-of-options", wt];
        File.SetLastWriteTimeUtc(Path.Combine(wt, "f"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var result = main.WithHooksOff(new HostGit(wt, [], NoUserConfig).FindPrograms().Hooks).Run(remove);

        Assert.False(result.Ok);
        Assert.Contains("untracked files", result.Stderr);
        Assert.Empty(Ran(markers));

        // The control: listing only the main checkout's config, as every call does, misses it.
        File.SetLastWriteTimeUtc(Path.Combine(wt, "f"), new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.False(main.Run(remove).Ok);
        Assert.Equal(["evil"], Ran(markers));
    }

    [Fact]
    public void ConfigFromPensEnvironment_IsKept_ButCantTurnAHookBackOn()
    {
        var markers = _t.Sub("markers");
        var repo = Git.Repo(_t.Sub("repo"));
        File.AppendAllText(Path.Combine(repo, ".git", "config"), ConfigHook("evil", markers, "evil"));
        var env = new Dictionary<string, string>(NoUserConfig)
        {
            ["GIT_CONFIG_COUNT"] = "2",
            ["GIT_CONFIG_KEY_0"] = "hook.evil.enabled",
            ["GIT_CONFIG_VALUE_0"] = "true",
            ["GIT_CONFIG_KEY_1"] = "core.abbrev",
            ["GIT_CONFIG_VALUE_1"] = "12",
            // Git reads this after the GIT_CONFIG_COUNT settings, so left in it would turn the hook and its event back
            // on, the event's switch included.
            ["GIT_CONFIG_PARAMETERS"] = "'hook.evil.enabled'='true' 'hook.reference-transaction.enabled'='true'",
        };
        var git = new HostGit(repo, [], env);
        var head = git.ReadOutput("rev-parse", "HEAD");

        git.ReadOutput("update-ref", "refs/heads/a", head);

        Assert.Empty(Ran(markers));
        Assert.Equal(12, git.ReadOutput("rev-parse", "--short", "HEAD").Length);
    }

    [Fact]
    public void AGitConfigInPensEnvironment_CantHideTheRepoConfigFromTheHookListing()
    {
        var markers = _t.Sub("markers");
        var repo = Git.Repo(_t.Sub("repo"));
        // With GIT_CONFIG set, git config reads only that file, while the other commands read the repo's config.
        var elsewhere = Path.Combine(_t.Path, "elsewhere.gitconfig");
        File.WriteAllText(elsewhere, "[core]\n\tabbrev = 12\n");
        File.AppendAllText(Path.Combine(repo, ".git", "config"),
            "[hook \"reference-transaction\"]\n\tparallel = true\n" + ConfigHook("evil", markers, "evil"));
        var git = new HostGit(repo, [], new Dictionary<string, string>(NoUserConfig) { ["GIT_CONFIG"] = elsewhere });
        var head = git.ReadOutput("rev-parse", "HEAD");

        git.ReadOutput("update-ref", "refs/heads/a", head);

        Assert.Empty(Ran(markers));
        Assert.Contains("evil", ConfigPrograms.Parse(git.Run(ConfigPrograms.ListArgs).Stdout).Hooks);
        Assert.NotEqual(12, git.ReadOutput("rev-parse", "--short", "HEAD").Length);
    }

    /// <summary>Runs a call of <paramref name="git"/> that writes its own environment to a file.</summary>
    private Dictionary<string, string> EnvironmentOf(HostGit git)
    {
        var dump = Path.Combine(_t.Path, "env.txt");
        File.Delete(dump);
        git.WithConfig(["-c", $"alias.dumpenv=!env > '{dump}'"]).ReadOutput("dumpenv");
        return File.ReadAllLines(dump).Where(line => line.Contains('=', StringComparison.Ordinal))
            .Select(line => line.Split('=', 2)).DistinctBy(pair => pair[0]).ToDictionary(pair => pair[0], pair => pair[1]);
    }

    /// <summary>
    /// pen worktree remove's Git call runs from the main checkout, whose config is all its own listing reads, while
    /// the git status Git runs in the target reads the target's config.worktree: what that names is off too.
    /// </summary>
    [Fact]
    public void WorktreeRemovesGit_TurnsOffTheHooksAndFilterDriversNamedOnlyInTheTargetsOwnConfig()
    {
        var markers = _t.Sub("markers");
        var repo = Git.Repo(_t.Sub("repo"));
        Git.Run(repo, "config", "extensions.worktreeConfig", "true");
        var wt = Path.Combine(_t.Path, "wt");
        Git.Run(repo, "worktree", "add", "-q", "--detach", wt);
        File.WriteAllText(Path.Combine(repo, ".git", "worktrees", "wt", "config.worktree"),
            ConfigHook("evil", markers, "evil") + $"[filter \"planted\"]\n\tclean = \"echo planted >> {markers}/planted\"\n");
        var host = _t.Host();
        Directory.CreateDirectory(host.Home);
        var project = Project.Resolve(repo, host);
        var command = new WorktreeRemoveCommand(host, project, repo, TimeProvider.System) { GitEnv = NoUserConfig };

        var env = EnvironmentOf(command.CreateGit(WorktreeToRemove.Find(wt, repo, host, project)));

        var count = int.Parse(env["GIT_CONFIG_COUNT"], System.Globalization.CultureInfo.InvariantCulture);
        var settings = Enumerable.Range(0, count)
            .Select(index => env[$"GIT_CONFIG_KEY_{index}"] + "=" + env[$"GIT_CONFIG_VALUE_{index}"]).ToList();
        Assert.Contains("hook.evil.enabled=false", settings);
        Assert.Contains("filter.planted.clean=", settings);
        Assert.Contains("filter.planted.required=false", settings);
        // The control: the main checkout's config, which every call lists for itself, names neither.
        var inMain = new HostGit(repo, [], NoUserConfig).FindPrograms();
        Assert.DoesNotContain("evil", inMain.Hooks);
        Assert.DoesNotContain("planted", inMain.FilterDrivers);
        Assert.Contains("evil", new HostGit(wt, [], NoUserConfig).FindPrograms().Hooks);
        Assert.Empty(Ran(markers));
    }

    [Fact]
    public void WithoutFilters_SetsGitLfsSkipSmudge_InTheCallsEnvironment_AndPlainHostGitDoesnt()
    {
        var repo = Git.Repo(_t.Sub("repo"));
        var env = new Dictionary<string, string>(NoUserConfig) { ["GIT_LFS_SKIP_SMUDGE"] = "0" };

        var without = EnvironmentOf(new HostGit(repo, [], env).WithoutFilters([]));
        var plain = EnvironmentOf(new HostGit(repo, [], env));

        Assert.Equal("1", without["GIT_LFS_SKIP_SMUDGE"]);
        Assert.Equal("0", plain["GIT_LFS_SKIP_SMUDGE"]);
    }

    [Fact]
    public void EveryCall_TurnsOffEveryHookEventByItsSwitch_InTheEnvironmentGitRuns()
    {
        var repo = Git.Repo(_t.Sub("repo"));

        var environment = EnvironmentOf(new HostGit(repo, [], NoUserConfig));

        var count = int.Parse(environment["GIT_CONFIG_COUNT"], System.Globalization.CultureInfo.InvariantCulture);
        var settings = Enumerable.Range(0, count)
            .Select(n => KeyValuePair.Create(environment[$"GIT_CONFIG_KEY_{n}"], environment[$"GIT_CONFIG_VALUE_{n}"]))
            .ToList();
        foreach (var hookEvent in ConfigPrograms.HookEvents)
            Assert.Contains(KeyValuePair.Create($"hook.{hookEvent}.enabled", "false"), settings);
    }

    [Fact]
    public void AHookTheListingNeverSaw_IsOffByItsEventsSwitch_AloneAndPlainGitRunsIt()
    {
        GitFeatures.SkipUnlessGit(2, 55, "turn off an event's hooks with hook.<event>.enabled");
        var markers = _t.Sub("markers");
        var repo = Git.Repo(_t.Sub("repo"));
        var late = Path.Combine(_t.Path, "late.gitconfig");
        File.WriteAllText(late, ConfigHook("late", markers, "late"));
        // The call's own alias writes the hook into the config, and a Git it runs (which inherits the environment
        // with the switches) updates a ref: the listing of that call was made before the hook was there, so no
        // setting names it, and the event's switch (not made a hook's own by hook.<event>.* config) is all there is.
        var plant = Path.Combine(_t.Path, "plant.sh");
        File.WriteAllText(plant, $"cat '{late}' >> '{repo}/.git/config'\ngit -C '{repo}' update-ref refs/heads/z HEAD\n");
        var git = new HostGit(repo, [], NoUserConfig);

        git.WithConfig(["-c", $"alias.plant=!sh '{plant}'"]).ReadOutput("plant");

        Assert.Equal("z", Git.Run(repo, "for-each-ref", "--format=%(refname:short)", "refs/heads/z").Trim());
        Assert.Contains("[hook \"late\"]", File.ReadAllText(Path.Combine(repo, ".git", "config")));
        Assert.Empty(Ran(markers));
        PlainGit(repo, NoUserConfig, "update-ref", "refs/heads/control", "HEAD");
        Assert.Equal(["late"], Ran(markers));
    }

    [Fact]
    public void AHookNamedInConfigByANameThatIsntUtf8_FailsTheCall_WithoutRunningGit()
    {
        var markers = _t.Sub("markers");
        var repo = Git.Repo(_t.Sub("repo"));
        var git = new HostGit(repo, [], NoUserConfig);
        var head = git.ReadOutput("rev-parse", "HEAD");
        File.AppendAllBytes(Path.Combine(repo, ".git", "config"),
            [.. "[hook \""u8, 0xff, .. Encoding.UTF8.GetBytes(ConfigHook("", markers, "bad")[7..])]);

        var result = git.Run("update-ref", "refs/heads/a", head);

        Assert.Equal(128, result.ExitCode);
        Assert.Contains("couldn't list the hooks", result.Stderr);
        Assert.Contains("isn't valid UTF-8", result.Stderr);
        Assert.Contains("rename it in the config, then try again", result.Stderr);
        Assert.Empty(Ran(markers));
        Assert.Null(git.TryReadOutput("rev-parse", "--verify", "-q", "refs/heads/a"));
        Assert.Contains("isn't valid UTF-8", Assert.Throws<PenException>(() => git.ReadOutput("status")).Message);
    }
}
