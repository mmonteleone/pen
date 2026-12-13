using System.Diagnostics;
using System.IO.Enumeration;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pen.Proxy.Events;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Health;
using Pen.Proxy.Platform;
using Pen.Proxy.Watching;
using Pen.Shared.Control;
using Pen.Shared.Git;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

/// <summary>The working-tree watcher through the real host, on a real tree, with the platform's notifications
/// (inotify on Linux, where pen-proxy runs) unless a test scripts them.</summary>
public sealed class TreeWatcherTests : IAsyncDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static readonly EnumerationOptions Everything = new()
    {
        AttributesToSkip = 0,
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
    };

    private readonly TempDir _dir = new("pen-watch.");
    private readonly string _tree;
    private readonly List<ProxyEvent> _published = [];
    private readonly RecordingLoggerProvider _readinessLog = new(typeof(Readiness).FullName!);
    private IHost? _host;
    private EventSubscription? _events;

    public TreeWatcherTests()
    {
        _tree = Path.Combine(_dir.Path, "tree");
        Git.Repo(_tree);
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private IHost Host => _host ?? throw new InvalidOperationException("the host isn't built");

    public async ValueTask DisposeAsync()
    {
        _events?.Dispose();
        if (_host is not null)
        {
            try
            {
                await _host.StopAsync(CancellationToken.None);
            }
            catch (IOException)
            {
                // A test whose watcher failed checks that itself.
            }
            _host.Dispose();
        }
        // Some tests leave directories their owner can't use; the temp dir goes whole.
        foreach (var directory in Directory.EnumerateDirectories(_dir.Path, "*", Everything).Prepend(_dir.Path))
        {
            try
            {
                File.SetUnixFileMode(
                    directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Gone, or a symlink to nothing.
            }
        }
        _dir.Dispose();
    }

    private string At(string relative) => Path.Combine(_tree, relative);

    /// <summary>Builds pen-proxy with the watcher on the tree, whose git dir is the tree's .git unless
    /// <paramref name="gitDir"/> says otherwise.</summary>
    /// <param name="watcher">More of the watcher's settings, each followed by a comma.</param>
    /// <param name="notifier">Notifications to use in place of the platform's.</param>
    /// <param name="names">Quarantine names to use in place of random ones.</param>
    /// <param name="time">The clock to use in place of the system's.</param>
    /// <param name="gitDir">The git dir, if not the tree's .git.</param>
    /// <param name="pinned">Kept entries to pin, relative to the tree: each is a pinned export in proxy.json, pinned
    /// to the directory there now, as start.sh would hand over once pen-mount mounted the filter over it.</param>
    /// <param name="unmounted">Kept entries that are pinned exports in proxy.json start.sh didn't mount: no pin.
    /// </param>
    private void Build(
        string watcher = "",
        ITreeNotifier? notifier = null,
        QuarantineNames? names = null,
        TimeProvider? time = null,
        string? gitDir = null,
        IReadOnlyList<string>? pinned = null,
        IReadOnlyList<string>? unmounted = null)
    {
        pinned ??= [];
        var exports = string.Join(", ", pinned.Concat(unmounted ?? [])
            .Select(kept => $$"""{ "Root": "{{At(kept)}}", "Pinned": true }"""));
        var json = $$"""
            { "Features": ["watcher"],
              "Watcher": { {{watcher}} "Tree": "{{_tree}}", "GitDir": "{{gitDir ?? At(".git")}}",
                "CanaryDirectory": "{{Path.Combine(_dir.Path, "canary")}}" },
              "GitFilter": { "Exports": [{{exports}}] } }
            """;
        var builder = TestProxyHost.CreateBuilder(_dir, json, time ?? TimeProvider.System, TreeWatcher.Feature);
        if (pinned.Count > 0)
        {
            builder.Services.AddSingleton(new PinnedRoots(pinned.ToDictionary(
                kept => At(kept),
                kept => Native.TryStat(At(kept), out var stat)
                    ? new RootPin(stat.File, stat.BirthTime)
                    : throw new IOException($"no {kept}"))));
        }
        builder.Logging.AddProvider(_readinessLog);
        if (notifier is not null)
            builder.Services.AddSingleton(notifier);
        if (names is not null)
            builder.Services.AddSingleton(names);
        _host = builder.Build();
        _events = Host.Services.GetRequiredService<EventPublisher>().Subscribe();
    }

    private async Task StartAsync(
        string watcher = "",
        ITreeNotifier? notifier = null,
        QuarantineNames? names = null,
        TimeProvider? time = null,
        string? gitDir = null,
        IReadOnlyList<string>? pinned = null)
    {
        Build(watcher, notifier, names, time, gitDir, pinned);
        await Host.StartAsync(Cancellation);
        await WaitUntilAsync(() => Host.Services.GetRequiredService<Readiness>().Snapshot().IsReady, "ready");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what, TimeSpan? within = null)
    {
        var deadline = DateTime.UtcNow + (within ?? Patience);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"never {what}");
            await Task.Delay(10, Cancellation);
        }
    }

    /// <summary>Takes the events published so far, adding them to those taken before.</summary>
    private List<ProxyEvent> Published()
    {
        while (_events is not null && _events.Reader.TryRead(out var published))
            _published.Add(published);
        return _published;
    }

    private List<GitMovedAside> Moves() => [.. Published().OfType<GitMovedAside>()];

    /// <summary>Lists every .git spelling in the tree but the tree's own, relative to it.</summary>
    private List<string> PlantedDotGits() =>
    [
        .. new FileSystemEnumerable<string>(
            _tree,
            static (ref entry) => entry.ToFullPath(),
            Everything)
        {
            ShouldIncludePredicate = static (ref entry) => DotGit.IsDotGit(entry.FileName),
            ShouldRecursePredicate = static (ref entry) =>
                !DotGit.IsDotGit(entry.FileName) && (entry.Attributes & FileAttributes.ReparsePoint) == 0,
        }.Select(path => Path.GetRelativePath(_tree, path)).Where(path => path != ".git"),
    ];

    /// <summary>Waits until no planted .git is left, and the moves published have settled: each is published just
    /// after its rename.</summary>
    private async Task WaitForNoPlantedDotGitAsync()
    {
        await WaitUntilAsync(() => PlantedDotGits().Count == 0, "moved every planted .git aside");
        var published = Moves().Count;
        var settled = Stopwatch.StartNew();
        while (settled.Elapsed < TimeSpan.FromMilliseconds(100))
        {
            await Task.Delay(10, Cancellation);
            if (Moves().Count != published)
            {
                published = Moves().Count;
                settled.Restart();
            }
        }
    }

    /// <summary>Runs Git in the tree, as the agent would. Git may fail when the watcher moves a .git it's making.
    /// </summary>
    private void TryGit(params string[] args)
    {
        try
        {
            Git.Run(_tree, args);
        }
        catch (InvalidOperationException)
        {
            // Moved aside under it.
        }
    }

    /// <summary>Plants as the agent would, which may fail when the watcher moves a .git it's making.</summary>
    private static void TryPlant(Action plant)
    {
        try
        {
            plant();
        }
        catch (IOException)
        {
            // Moved aside under it.
        }
    }

    /// <summary>Gets the bare repository outside the tree that tests point <c>.git</c> files at: in the tree, the
    /// watcher would break its layout.</summary>
    private string Evil => Path.Combine(_dir.Path, "evil");

    /// <summary>Makes a repository outside the tree, to move in.</summary>
    private string Outside(params string[] parts)
    {
        var path = _dir.Sub(["outside", .. parts]);
        Git.Run(path, "init", "-q");
        return path;
    }

    /// <summary>Plants a repository at a path in the tree with one rename of one made outside, so a scan on the clock
    /// never meets a .git that git init is still writing.</summary>
    private void Plant(string relative)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(At(relative))!);
        Directory.Move(Outside(relative.Split('/')), At(relative));
    }

    private static void SetMode(string path, string octal) =>
        File.SetUnixFileMode(path, (UnixFileMode)Convert.ToInt32(octal, 8));

    private static UnixFileMode ModeOf(string path) => File.GetUnixFileMode(path);

    // Each way of planting a repository

    [Theory]
    [InlineData("init", "src/a/.git")]
    [InlineData("moved in", "src/b/.git")]
    [InlineData("renamed into place", "src/c/.git")]
    [InlineData("gitfile pointing elsewhere", "src/d/.git")]
    [InlineData("upper case", "src/e/.GIT")]
    [InlineData("mixed case", "src/e/.Git")]
    [InlineData("deep and fast", "src/f/g/h/.git")]
    [InlineData("made by hand", "src/m/.git")]
    [InlineData("nested in a tree moved in", "src/n/x/y/.git")]
    [InlineData("symlink", "src/s/.git")]
    public async Task MovesAsideEachPlantedRepository(string how, string planted)
    {
        await StartAsync();

        switch (how)
        {
            case "init":
                TryGit("init", "-q", "src/a");
                break;
            case "moved in":
                Directory.CreateDirectory(At("src"));
                Directory.Move(Outside("b"), At("src/b"));
                break;
            case "renamed into place":
                Directory.CreateDirectory(At("src/c"));
                Git.Run(_tree, "init", "-q", "--bare", "src/c/x");
                Directory.Move(At("src/c/x"), At("src/c/.git"));
                break;
            case "gitfile pointing elsewhere":
                Git.Run(_tree, "init", "-q", "--bare", "src/d-bare");
                Directory.CreateDirectory(At("src/d"));
                File.WriteAllText(At("src/d/.git"), $"gitdir: {At("src/d-bare")}\n");
                break;
            case "upper case" or "mixed case":
                Directory.CreateDirectory(At("src/e"));
                Git.Run(_tree, "init", "-q", "--bare", "src/e/x");
                Directory.Move(At("src/e/x"), At(planted));
                break;
            case "deep and fast":
                Directory.CreateDirectory(At("src/f/g/h"));
                TryGit("init", "-q", "src/f/g/h");
                break;
            case "made by hand":
                TryPlant(() =>
                {
                    Directory.CreateDirectory(At("src/m/.git/objects"));
                    Directory.CreateDirectory(At("src/m/.git/refs"));
                    File.WriteAllText(At("src/m/.git/HEAD"), "ref: refs/heads/main\n");
                });
                break;
            case "nested in a tree moved in":
                Outside("n", "x", "y");
                Directory.CreateDirectory(At("src"));
                Directory.Move(Path.Combine(_dir.Path, "outside", "n"), At("src/n"));
                break;
            case "symlink":
                Directory.CreateDirectory(At("src/s"));
                File.CreateSymbolicLink(At("src/s/.git"), Outside("s"));
                break;
        }

        await WaitForNoPlantedDotGitAsync();
        await WaitUntilAsync(() => Moves().Any(move => move.Path == planted), $"reported moving {planted}");
        var moved = Moves().First(move => move.Path == planted);
        Assert.Equal(_tree, moved.Tree);
        Assert.StartsWith(planted + TreeRules.QuarantineInfix, moved.MovedTo, StringComparison.Ordinal);
        Assert.True(Path.Exists(At(moved.MovedTo)));
        Assert.Empty(Published().OfType<GitNotMovedAside>());
    }

    [Fact]
    public async Task MovesARepositoryMadeAgainAndAgain()
    {
        await StartAsync();

        for (var i = 0; i < 20; i++)
            TryGit("init", "-q", "src/loop");

        await WaitForNoPlantedDotGitAsync();
        Assert.Contains(Moves(), move => move.Path == "src/loop/.git");
        Assert.All(Moves(), move => Assert.True(Path.Exists(At(move.MovedTo))));
    }

    [Fact]
    public async Task MovesARepositoryPlantedInABurstOfNewDirectories()
    {
        await StartAsync();

        for (var i = 0; i < 1000; i++)
        {
            var directory = At($"node_modules/pkg{i / 100}/sub{i}");
            Directory.CreateDirectory(directory);
            for (var file = 0; file < 5; file++)
                File.WriteAllText(Path.Combine(directory, $"f{file}.js"), "module.exports = 1;\n");
            if (i == 500)
                TryGit("init", "-q", "node_modules/pkg5/sub500/x");
        }

        await WaitForNoPlantedDotGitAsync();
        Assert.Contains(Moves(), move => move.Path == "node_modules/pkg5/sub500/x/.git");
    }

    [Fact]
    public async Task AHostGitRunInAMovedRepositorysDirectoryFindsTheTreesOwn()
    {
        await StartAsync();
        TryGit("init", "-q", "src/a");

        await WaitForNoPlantedDotGitAsync();

        var top = Git.Run(At("src/a"), "rev-parse", "--show-toplevel").Trim();
        Assert.Equal(_tree, top);
    }

    [Fact]
    public async Task MovesWhatWasPlantedBeforeItStarted_BeforeItsReady()
    {
        Git.Run(_tree, "init", "-q", "before");
        Directory.CreateDirectory(At("deep/er"));
        Git.Run(_tree, "init", "-q", "--bare", "deep/er/.GIT");

        await StartAsync();

        Assert.Empty(PlantedDotGits());
        Assert.Equal(
            ["before/.git", "deep/er/.GIT"],
            Moves().Select(move => move.Path).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task MovesAFifoOrAFileCalledDotGit()
    {
        Directory.CreateDirectory(At("src/p"));
        Directory.CreateDirectory(At("src/q"));
        using (var mkfifo = Process.Start("mkfifo", [At("src/p/.git")]))
            await mkfifo.WaitForExitAsync(Cancellation);
        File.WriteAllText(At("src/q/.git"), "not a gitfile\n");

        await StartAsync();

        Assert.Empty(PlantedDotGits());
        Assert.Equal(2, Moves().Count);
    }

    // What it keeps

    [Fact]
    public async Task LeavesTheTreesOwnGitDirAlone()
    {
        await StartAsync();

        File.WriteAllText(At("file"), "x");
        Git.Run(_tree, "add", "file");
        Git.Run(_tree, "commit", "-q", "-m", "second");
        Directory.CreateDirectory(At(".git/inside/.git"));
        TryGit("init", "-q", "planted");

        await WaitForNoPlantedDotGitAsync();
        Assert.True(Directory.Exists(At(".git/objects")));
        Assert.True(Directory.Exists(At(".git/inside/.git")));
        Assert.Equal("second", Git.Run(_tree, "log", "-1", "--format=%s").Trim());
        Assert.Equal(["planted/.git"], Moves().Select(move => move.Path).Distinct());
    }

    [Fact]
    public async Task KeepsTheEntriesTheSessionStartedWith()
    {
        Git.Run(_tree, "init", "-q", "vendor/lib");
        Git.Run(_tree, "init", "-q", "vendor/other");

        await StartAsync(""" "Kept": ["vendor/lib/.git"], """, pinned: ["vendor/lib/.git"]);

        Assert.True(Directory.Exists(At("vendor/lib/.git")));
        Assert.Equal(["vendor/other/.git"], Moves().Select(move => move.Path));
        File.WriteAllText(At("vendor/lib/.git/description"), "changed");
        TryGit("init", "-q", "vendor/lib/nested");
        await WaitUntilAsync(
            () => Moves().Any(move => move.Path == "vendor/lib/nested/.git"), "moved the repository inside");
        await WaitUntilAsync(() => PlantedDotGits() is ["vendor/lib/.git"], "left only the kept entry");
        Assert.Equal(["vendor/other/.git", "vendor/lib/nested/.git"], Moves().Select(move => move.Path).Distinct());
    }

    [Fact]
    public async Task AKeptEntryTheHostReplaces_IsMovedAside_AndSoIsOneTheAgentPlantsAfterIt()
    {
        Git.Run(_tree, "init", "-q", "vendor/lib");
        Git.Run(_tree, "init", "-q", "vendor/next");

        await StartAsync(""" "Kept": ["vendor/lib/.git", "vendor/next/.git"], """,
            pinned: ["vendor/lib/.git", "vendor/next/.git"]);

        // The host re-clones (made beside the tree, as the watcher would move a .git aside as it's being made): the
        // new .git is another directory, which the filter never served.
        Git.Run(_dir.Path, "init", "-q", "relib");
        Directory.Delete(At("vendor/lib"), recursive: true);
        Directory.Move(Path.Combine(_dir.Path, "relib"), At("vendor/lib"));
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "vendor/lib/.git"), "moved the new clone's .git");

        // The host removes the other; the agent plants a .git with a config of its own where it was (made beside the
        // tree and moved in whole, so the watcher can't move it aside half made).
        var planted = Directory.CreateDirectory(Path.Combine(_dir.Path, "planted", ".git")).FullName;
        File.WriteAllText(Path.Combine(planted, "config"), "[core]\n\tfsmonitor = touch PWNED\n");
        Directory.Delete(At("vendor/next"), recursive: true);
        Directory.Move(Path.Combine(_dir.Path, "planted"), At("vendor/next"));
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "vendor/next/.git"), "moved the planted .git");
        await WaitUntilAsync(() => PlantedDotGits() is [], "left no .git at either path");
    }

    [Fact]
    public async Task AKeptEntryWithNoPin_IsMovedAside()
    {
        Git.Run(_tree, "init", "-q", "vendor/lib");
        Git.Run(_tree, "init", "-q", "vendor/kept");

        // vendor/lib's export wasn't mounted (start.sh handed over no pin for it): it isn't kept.
        Build(""" "Kept": ["vendor/lib/.git", "vendor/kept/.git"], """, pinned: ["vendor/kept/.git"],
            unmounted: ["vendor/lib/.git"]);
        await Host.StartAsync(Cancellation);
        await WaitUntilAsync(() => Host.Services.GetRequiredService<Readiness>().Snapshot().IsReady, "ready");

        Assert.Equal(["vendor/lib/.git"], Moves().Select(move => move.Path));
        Assert.True(Directory.Exists(At("vendor/kept/.git")));
    }

    [Fact]
    public async Task KeepsTheGitFilesHostGitMakesForSubmodulesAndWorktrees()
    {
        var library = Git.Repo(Path.Combine(_dir.Path, "library"));
        Git.Run(_tree, "-c", "protocol.file.allow=always", "submodule", "add", "-q", library, "before");
        await StartAsync();

        Git.Run(_tree, "-c", "protocol.file.allow=always", "submodule", "add", "-q", library, "sub");
        Git.Run(_tree, "worktree", "add", "-q", "wt");
        TryGit("init", "-q", "marker");
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "marker/.git"), "moved the marker");

        Assert.Equal(["marker/.git"], Moves().Select(move => move.Path).Distinct());
        Assert.Equal(
            ["before/.git", "sub/.git", "wt/.git"],
            PlantedDotGits().Order(StringComparer.Ordinal));
        Assert.Equal(_tree + "/wt", Git.Run(At("wt"), "rev-parse", "--show-toplevel").Trim());
    }

    [Fact]
    public async Task MovesAGitFilePointingAtAModuleThatIsntThere()
    {
        await StartAsync();

        Directory.CreateDirectory(At("sub"));
        File.WriteAllText(At("sub/.git"), "gitdir: ../.git/modules/missing\n");

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal(["sub/.git"], Moves().Select(move => move.Path));
    }

    [Fact]
    public async Task KeepsEveryShapeOfGitFileHostGitMakes()
    {
        var library = Git.Repo(Path.Combine(_dir.Path, "library"));
        var middle = Git.Repo(Path.Combine(_dir.Path, "middle"));
        Git.Run(middle, "-c", "protocol.file.allow=always", "submodule", "add", "-q", library, "inner");
        Git.Run(middle, "commit", "-q", "-m", "inner");
        await StartAsync();

        // A name with '/' in it (.git/modules/a/b), a submodule's own (.git/modules/m/modules/inner), a submodule's
        // linked worktree (.git/modules/m/worktrees/mwt) and the tree's (.git/worktrees/wt).
        Git.Run(_tree, "-c", "protocol.file.allow=always", "submodule", "add", "-q", "--name", "a/b", library, "x/y");
        Git.Run(_tree, "-c", "protocol.file.allow=always", "submodule", "add", "-q", middle, "m");
        Git.Run(_tree, "-c", "protocol.file.allow=always", "submodule", "update", "-q", "--init", "--recursive");
        Git.Run(At("m"), "worktree", "add", "-q", "../mwt");
        Git.Run(_tree, "worktree", "add", "-q", "wt");
        TryGit("init", "-q", "marker");
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "marker/.git"), "moved the marker");

        Assert.Equal(["marker/.git"], Moves().Select(move => move.Path).Distinct());
        Assert.Equal(
            ["m/.git", "m/inner/.git", "mwt/.git", "wt/.git", "x/y/.git"],
            PlantedDotGits().Order(StringComparer.Ordinal));
        Assert.Equal(
            At(".git/modules/m/modules/inner"), Git.Run(At("m/inner"), "rev-parse", "--absolute-git-dir").Trim());
    }

    [Fact]
    public async Task KeepsTheGitFilesHostGitMakesForSubmodulesInALinkedWorktree()
    {
        // The tree is a linked worktree of a repository beside it, whose submodules host Git puts under
        // main/.git/worktrees/tree/modules/: one whose name has '/' in it, and one with a submodule of its own.
        var library = Git.Repo(Path.Combine(_dir.Path, "library"));
        var middle = Git.Repo(Path.Combine(_dir.Path, "middle"));
        Git.Run(middle, "-c", "protocol.file.allow=always", "submodule", "add", "-q", library, "deep/inner");
        Git.Run(middle, "commit", "-q", "-m", "inner");
        var main = Git.Repo(Path.Combine(_dir.Path, "main"));
        Git.Run(main, "-c", "protocol.file.allow=always", "submodule", "add", "-q", library, "mods/s");
        Git.Run(main, "-c", "protocol.file.allow=always", "submodule", "add", "-q", middle, "m");
        Git.Run(main, "commit", "-q", "-m", "submodules");
        Directory.Delete(_tree, recursive: true);
        Git.Run(main, "worktree", "add", "-q", _tree);
        Git.Run(_tree, "-c", "protocol.file.allow=always", "submodule", "update", "-q", "--init", "--recursive");
        var common = Path.Combine(main, ".git");
        Assert.Equal(
            Path.Combine(common, "worktrees/tree/modules/m/modules/deep/inner"),
            Git.Run(At("m/deep/inner"), "rev-parse", "--absolute-git-dir").Trim());
        await StartAsync(gitDir: common);

        Git.Run(At("mods/s"), "worktree", "add", "-q", "../../swt");
        TryGit("init", "-q", "marker");
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "marker/.git"), "moved the marker");

        Assert.Equal(["marker/.git"], Moves().Select(move => move.Path).Distinct());
        Assert.Equal(
            ["m/.git", "m/deep/inner/.git", "mods/s/.git", "swt/.git"],
            PlantedDotGits().Order(StringComparer.Ordinal));
        Assert.Equal(
            Path.Combine(common, "worktrees/tree/modules/mods/s"),
            Git.Run(At("mods/s"), "rev-parse", "--absolute-git-dir").Trim());
    }

    [Theory]
    [InlineData("modules/sub/refs/heads/x")]
    [InlineData("modules/sub/objects/ab")]
    [InlineData("modules/sub/modules")]
    [InlineData("modules/sub/worktrees/a/b")]
    [InlineData("modules/sub/modules/inner/logs")]
    [InlineData("worktrees/wt/x")]
    [InlineData("worktrees/wt/refs/heads")]
    [InlineData("worktrees/wt/modules")]
    [InlineData("worktrees/wt/modules/sub/objects/ab")]
    [InlineData("worktrees/nohead/modules/sub")]
    public async Task MovesAGitFilePointingAnywhereElseInAGitDirUnderModulesOrWorktrees(string under)
    {
        Git.Run(_tree, "init", "-q", "--bare", ".git/modules/sub");
        Git.Run(_tree, "init", "-q", "--bare", ".git/modules/sub/modules/inner");
        Git.Run(_tree, "init", "-q", "--bare", ".git/worktrees/wt");
        Git.Run(_tree, "init", "-q", "--bare", ".git/worktrees/wt/modules/sub");
        Directory.CreateDirectory(At(".git/" + under));
        Directory.CreateDirectory(At("w"));
        File.WriteAllText(At("w/.git"), $"gitdir: ../.git/{under}\n");

        await StartAsync();

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal(["w/.git"], Moves().Select(move => move.Path));
    }

    [Fact]
    public async Task MovesAGitFilePointingIntoAGitDirThatIsntTheOneItStartedWith()
    {
        await StartAsync();

        // The git dir by its path replaced, as the session's wiring keeps the agent from doing.
        Directory.Move(At(".git"), Path.Combine(_dir.Path, "started-with"));
        Git.Run(_tree, "init", "-q", "--bare", ".git/modules/sub");
        Directory.CreateDirectory(At("sub"));
        File.WriteAllText(At("sub/.git"), "gitdir: ../.git/modules/sub\n");

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal(["sub/.git"], Moves().Select(move => move.Path));
    }

    [Fact]
    public async Task KeepsAGitFileWhoseModuleAppearsWithinItsPatience()
    {
        await StartAsync();

        // In the order git submodule add takes: the file, then the directory it points at.
        Directory.CreateDirectory(At("sub"));
        File.WriteAllText(At("sub/.git"), "gitdir: ../.git/modules/sub\n");
        await Task.Delay(100, Cancellation);
        Git.Run(_tree, "init", "-q", "--bare", ".git/modules/sub");
        await Task.Delay(TimeSpan.FromSeconds(1.5), Cancellation);
        TryGit("init", "-q", "marker");
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "marker/.git"), "moved the marker");

        Assert.Equal(["sub/.git"], PlantedDotGits());
        Assert.Equal(["marker/.git"], Moves().Select(move => move.Path).Distinct());
    }

    [Fact]
    public async Task MovesAKeptGitFileOnceItsRewrittenToPointElsewhere()
    {
        var library = Git.Repo(Path.Combine(_dir.Path, "library"));
        Git.Run(_tree, "-c", "protocol.file.allow=always", "submodule", "add", "-q", library, "sub");
        Git.Run(_dir.Path, "init", "-q", "--bare", "evil");
        await StartAsync();
        Assert.Empty(Moves());

        File.WriteAllText(At("sub/.git"), $"gitdir: {Evil}\n");

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal(["sub/.git"], Moves().Select(move => move.Path));
    }

    [Fact]
    public async Task KeepsEveryKeptGitFilePastTheLimit_NotReadyMeanwhile_AndStillMovesAPlantedRepository()
    {
        Git.Run(_tree, "init", "-q", "--bare", ".git/modules/sub");
        for (var i = 0; i <= TreeScanner.MaxTracked; i++)
        {
            Directory.CreateDirectory(At($"subs/s{i}"));
            File.WriteAllText(At($"subs/s{i}/.git"), "gitdir: ../../.git/modules/sub\n");
        }
        // Lag enough that looking again at each of them, under load, doesn't make the watcher behind for that.
        Build(""" "MaxLag": "00:00:10", """);
        await Host.StartAsync(Cancellation);
        // The log names only the first reason in a stretch of not being ready; the snapshot names the latest, which
        // comes to be this one once the scanner has caught up.
        await WaitUntilAsync(
            () => Host.Services.GetRequiredService<Readiness>().Snapshot().Components
                .Single(component => component.Component == TreeWatcher.ComponentName)
                .Detail == WatcherHeartbeat.TooManyGitFilesDetail,
            "not ready for too many .git files",
            TimeSpan.FromSeconds(60));

        Plant("src/evil");

        await WaitUntilAsync(() => Moves().Count > 0, "moved the planted repository");
        Assert.Equal(["src/evil/.git"], Moves().Select(move => move.Path).Distinct());
        Assert.Equal(TreeScanner.MaxTracked + 1, PlantedDotGits().Count);
        Assert.DoesNotContain("watcher is Ready", WatcherReadiness());

        // No longer past the limit once one is gone, which the next look again on the clock finds.
        File.Delete(At("subs/s0/.git"));
        await WaitUntilAsync(
            () => Host.Services.GetRequiredService<Readiness>().Snapshot().IsReady, "ready", TimeSpan.FromSeconds(60));
        Assert.Equal(["src/evil/.git"], Moves().Select(move => move.Path).Distinct());
    }

    [Fact]
    public async Task ChecksEveryWaitingGitFilePastTheLimit_NotReadyMeanwhile_AndStillMovesAPlantedRepository()
    {
        // An empty .git file waits for its content, within its patience, rather than being kept.
        for (var i = 0; i <= TreeScanner.MaxTracked; i++)
        {
            Directory.CreateDirectory(At($"subs/s{i}"));
            File.WriteAllBytes(At($"subs/s{i}/.git"), []);
        }
        // A clock whose timestamps stand still until the test moves them, so that no file's patience runs out however
        // slow the machine, and none is moved aside meanwhile.
        var time = new SteppingTimeProvider(TimeSpan.Zero);
        Build(""" "MaxLag": "00:00:10", "GitFilePatience": "00:00:10", """, time: time);
        await Host.StartAsync(Cancellation);
        await WaitUntilAsync(
            () => Host.Services.GetRequiredService<Readiness>().Snapshot().Components
                .Single(component => component.Component == TreeWatcher.ComponentName)
                .Detail == WatcherHeartbeat.TooManyGitFilesDetail,
            "not ready for too many .git files",
            TimeSpan.FromSeconds(60));

        Plant("src/evil");

        await WaitUntilAsync(() => Moves().Count > 0, "moved the planted repository");
        Assert.Equal(["src/evil/.git"], Moves().Select(move => move.Path).Distinct());
        Assert.Equal(TreeScanner.MaxTracked + 1, PlantedDotGits().Count);
        Assert.DoesNotContain("watcher is Ready", WatcherReadiness());

        // No longer past the limit once one is gone, which the next look again on the clock finds: move the clock far
        // enough for that, but well within every file's patience.
        File.Delete(At("subs/s0/.git"));
        time.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(
            () => Host.Services.GetRequiredService<Readiness>().Snapshot().IsReady, "ready", TimeSpan.FromSeconds(60));
        Assert.Equal(["src/evil/.git"], Moves().Select(move => move.Path).Distinct());
    }

    [Fact]
    public async Task LeavesAnEmptyGitFileWithinItsPatience_AndMovesItOnceWritten()
    {
        await StartAsync(""" "GitFilePatience": "00:00:10", """);
        Directory.CreateDirectory(At("sub"));
        Git.Run(_dir.Path, "init", "-q", "--bare", "evil");
        await using (File.Create(At("sub/.git")))
        {
        }
        TryGit("init", "-q", "marker");
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "marker/.git"), "moved the marker");
        Assert.Contains("sub/.git", PlantedDotGits());

        File.WriteAllText(At("sub/.git"), $"gitdir: {Evil}\n");

        await WaitForNoPlantedDotGitAsync();
        Assert.Contains(Moves(), move => move.Path == "sub/.git");
    }

    [Fact]
    public async Task MovesAnEmptyGitFileOnceItsPatienceRunsOut()
    {
        await StartAsync(""" "GitFilePatience": "00:00:00.300", """);
        Directory.CreateDirectory(At("sub"));

        await using (File.Create(At("sub/.git")))
        {
        }

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal(["sub/.git"], Moves().Select(move => move.Path));
    }

    [Fact]
    public async Task MovesAGitFileWithAnotherName_SoItCantBeRewrittenThroughIt()
    {
        await StartAsync();
        Git.Run(_dir.Path, "init", "-q", "--bare", "evil");
        Directory.CreateDirectory(At("src/h"));
        File.WriteAllText(At("src/x"), "");

        File.CreateHardLink(At("src/h/.git"), At("src/x"));

        await WaitForNoPlantedDotGitAsync();
        File.WriteAllText(At("src/x"), $"gitdir: {Evil}\n");
        Assert.Equal(["src/h/.git"], Moves().Select(move => move.Path));
        Assert.Equal(At(".git"), Git.Run(At("src/h"), "rev-parse", "--absolute-git-dir").Trim());
    }

    [Theory]
    [InlineData("rewritten in place")]
    [InlineData("rewritten through another name")]
    public async Task MovesAKeptGitFileChangedWithNoNotificationNamingIt(string how)
    {
        var library = Git.Repo(Path.Combine(_dir.Path, "library"));
        Git.Run(_tree, "-c", "protocol.file.allow=always", "submodule", "add", "-q", library, "sub");
        Git.Run(_dir.Path, "init", "-q", "--bare", "evil");
        // Notifications report nothing here, as for a write through a mapping or a name they don't tie to this one.
        await StartAsync(notifier: new ScriptedTreeNotifier());
        Assert.Empty(Moves());

        if (how == "rewritten in place")
        {
            File.WriteAllText(At("sub/.git"), $"gitdir: {Evil}\n");
        }
        else
        {
            File.CreateHardLink(At("other"), At("sub/.git"));
            File.WriteAllText(At("other"), $"gitdir: {Evil}\n");
        }

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal(["sub/.git"], Moves().Select(move => move.Path));
    }

    [Fact]
    public async Task MovesAWaitingGitFileRewrittenThroughAnotherName_BeforeItsPatienceRunsOut()
    {
        await StartAsync(""" "GitFilePatience": "00:00:10", """, new ScriptedTreeNotifier());
        Git.Run(_dir.Path, "init", "-q", "--bare", "evil");
        Directory.CreateDirectory(At("sub"));
        File.WriteAllText(At("sub/.git"), "");
        Git.Run(_tree, "init", "-q", "planted");
        var notices = ((ScriptedTreeNotifier)Host.Services.GetRequiredService<ITreeNotifier>()).Notices;
        notices.Appeared(At("sub/.git"));
        notices.Appeared(At("planted/.git"));
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "planted/.git"), "moved the marker");
        Assert.Contains("sub/.git", PlantedDotGits());

        File.CreateHardLink(At("other"), At("sub/.git"));
        File.WriteAllText(At("other"), $"gitdir: {Evil}\n");

        await WaitUntilAsync(
            () => Moves().Any(move => move.Path == "sub/.git"), "moved the rewritten file", TimeSpan.FromSeconds(3));
        Assert.Empty(PlantedDotGits());
    }

    [Theory]
    [InlineData("L/../../.git/modules/sub")]
    [InlineData("{tree}/a/L/../../.git/modules/sub")]
    [InlineData("../.git/modules/link/sub")]
    [InlineData("{tree}/.git/modules/link/sub")]
    public async Task MovesAGitFileWhosePathLeadsThroughASymlink(string pointsAt)
    {
        // Each path names the tree's own module as text, but Git follows the symlink to the repository outside.
        Git.Run(_tree, "init", "-q", "--bare", ".git/modules/sub");
        var outside = _dir.Sub("outside", "x");
        Git.Run(outside, "init", "-q", "--bare", ".git/modules/sub");
        Directory.CreateDirectory(Path.Combine(outside, "y", "z"));
        Directory.CreateDirectory(At("a"));
        Directory.CreateSymbolicLink(At("a/L"), Path.Combine(outside, "y", "z"));
        Directory.CreateSymbolicLink(At(".git/modules/link"), Path.Combine(outside, ".git", "modules"));
        File.WriteAllText(At("a/.git"), $"gitdir: {pointsAt.Replace("{tree}", _tree, StringComparison.Ordinal)}\n");
        Assert.Equal(
            Path.Combine(outside, ".git", "modules", "sub"),
            Git.Run(At("a"), "rev-parse", "--absolute-git-dir").Trim());

        await StartAsync(notifier: new ScriptedTreeNotifier());

        Assert.Equal(["a/.git"], Moves().Select(move => move.Path));
        Assert.Empty(PlantedDotGits());
    }

    [Theory]
    [InlineData("kept")]
    [InlineData("waiting")]
    public async Task MovesAGitFileRewrittenThroughAMapping_WhoseStatNeverChanged(string how)
    {
        Git.Run(_dir.Path, "init", "-q", "--bare", "evil");
        Git.Run(_tree, "init", "-q", "--bare", ".git/modules/sub");
        Directory.CreateDirectory(At("sub"));
        var evil = Encoding.UTF8.GetBytes($"gitdir: {Evil}\n");
        var valid = Encoding.UTF8.GetBytes(how == "kept" ? "gitdir: ../.git/modules/sub" : "gitdir: ../.git/modules/x");
        // Padded with newlines, which Git drops, to the length of what replaces it.
        byte[] padded = [.. valid, .. Enumerable.Repeat((byte)'\n', evil.Length - valid.Length)];
        File.WriteAllBytes(At("sub/.git"), padded);
        await StartAsync(""" "GitFilePatience": "00:00:10", """, new ScriptedTreeNotifier());
        Assert.Equal(["sub/.git"], PlantedDotGits());

        using var mapping = MemoryMappedFile.CreateFromFile(
            At("sub/.git"), FileMode.Open, null, 0, MemoryMappedFileAccess.ReadWrite);
        using var view = mapping.CreateViewAccessor(0, padded.Length);
        // The first write to the mapped page moves the file's times, and the watcher reads it again, unchanged. Later
        // writes to that page move neither.
        view.Write(0, padded[0]);
        await Task.Delay(TimeSpan.FromSeconds(1), Cancellation);
        Assert.Empty(Moves());
        view.WriteArray(0, evil, 0, evil.Length);

        await WaitUntilAsync(
            () => Moves().Any(move => move.Path == "sub/.git"), "moved the rewritten file", TimeSpan.FromSeconds(3));
        Assert.Empty(PlantedDotGits());
    }

    [Fact]
    public async Task MovesAGitFileItWouldKeep_WhenItHasAnotherName()
    {
        Git.Run(_tree, "init", "-q", "--bare", ".git/modules/sub");
        Directory.CreateDirectory(At("sub"));
        File.WriteAllText(At("sub/.git"), "gitdir: ../.git/modules/sub\n");
        File.CreateHardLink(At("other"), At("sub/.git"));

        await StartAsync(notifier: new ScriptedTreeNotifier());

        Assert.Equal(["sub/.git"], Moves().Select(move => move.Path));
    }

    // Names that aren't UTF-8 (Linux)

    [Fact]
    public async Task MovesARepositoryUnderADirectoryWhoseNameIsntUtf8()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux takes names that aren't UTF-8");
        await StartAsync();

        Shell("""mkdir "$(printf 'bad\377')" && cd "$(printf 'bad\377')" && git init -q""");

        await WaitUntilAsync(() => Moves().Any(move => move.Path == "\"bad\\377/.git\""), "moved it");
        var moved = Moves().First(move => move.Path == "\"bad\\377/.git\"");
        Assert.StartsWith("\"bad\\377/.git" + TreeRules.QuarantineInfix, moved.MovedTo, StringComparison.Ordinal);
        // Moved while git init ran, it may be made again, and the next scan of the directory moves that too.
        await WaitUntilAsync(() => Shell("""test -e "$(printf 'bad\377')/.git" """) == 1, "moved it again");
        Assert.Equal(0, Shell("""cd "$(printf 'bad\377')" && git rev-parse --show-toplevel""", out var top));
        Assert.Equal(_tree, top.Trim());
    }

    [Fact]
    public async Task MovesARepositoryMadeLaterUnderADirectoryWhoseNameIsntUtf8()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "only Linux takes names that aren't UTF-8");
        await StartAsync();
        Shell("""mkdir -p "$(printf 'bad\377')/deeper" """);
        TryGit("init", "-q", "marker");
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "marker/.git"), "moved the marker");

        // Watched by the bytes of its names, like any other.
        Shell("""cd "$(printf 'bad\377')/deeper" && git init -q""");

        await WaitUntilAsync(
            () => Moves().Any(move => move.Path == "\"bad\\377/deeper/.git\""), "moved the later repository");
        Assert.Equal(1, Shell("""test -e "$(printf 'bad\377')/deeper/.git" """));
    }

    /// <summary>Runs a shell script in the tree, as the agent would.</summary>
    /// <returns>Its exit code.</returns>
    private int Shell(string script) => Shell(script, out _);

    private int Shell(string script, out string output)
    {
        var start = new ProcessStartInfo("sh", ["-c", script])
        {
            WorkingDirectory = _tree,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var shell = Process.Start(start)!;
        var error = shell.StandardError.ReadToEndAsync(Cancellation);
        output = shell.StandardOutput.ReadToEnd();
        shell.WaitForExit();
        output += error.Result;
        return shell.ExitCode;
    }

    [Fact]
    public async Task DoesntFollowASymlinkOutOfTheTree()
    {
        var outside = Outside("linked");
        Directory.CreateDirectory(At("src"));
        Directory.CreateSymbolicLink(At("src/link"), outside);

        await StartAsync();
        TryGit("init", "-q", "marker");
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "marker/.git"), "moved the marker");

        Assert.True(Directory.Exists(Path.Combine(outside, ".git")));
        Assert.Equal(["marker/.git"], Moves().Select(move => move.Path).Distinct());
    }

    // Names and permissions

    [Fact]
    public async Task MovesToAQuarantineNameNoOneHas()
    {
        Directory.CreateDirectory(At("src/a/.git.pen-quarantine-0000000000000001"));
        File.WriteAllText(At("src/a/.git.pen-quarantine-0000000000000002"), "taken");
        ulong suffix = 0;
        await StartAsync(names: new QuarantineNames(() => ++suffix));

        TryGit("init", "-q", "src/a");

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal("src/a/.git.pen-quarantine-0000000000000003", Moves()[0].MovedTo);
        Assert.Equal("taken", File.ReadAllText(At("src/a/.git.pen-quarantine-0000000000000002")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(At("src/a/.git.pen-quarantine-0000000000000001")));
    }

    /// <summary>
    /// A .git directory moved aside has its HEAD renamed too, so Git doesn't take it for a bare repo under its new
    /// name; a .git file moved aside is left as it is.
    /// </summary>
    [Fact]
    public async Task ADotGitDirectoryMovedAside_IsNoBareRepo()
    {
        await StartAsync();
        // Made whole outside the tree, where its layout isn't broken, then renamed into place, so it's moved aside
        // with its HEAD.
        Git.Run(_dir.Path, "init", "-q", "--bare", "plant");
        Directory.CreateDirectory(At("src/a"));
        Directory.Move(Path.Combine(_dir.Path, "plant"), At("src/a/.git"));
        Directory.CreateDirectory(At("src/b"));
        File.WriteAllText(At("src/b/.git"), "gitdir: /elsewhere\n");

        await WaitForNoPlantedDotGitAsync();

        var movedDir = At(Assert.Single(Moves(), move => move.Path == "src/a/.git").MovedTo);
        Assert.False(File.Exists(Path.Combine(movedDir, "HEAD")));
        Assert.True(File.Exists(Path.Combine(movedDir, "HEAD.pen-quarantine")));
        Assert.True(Directory.Exists(Path.Combine(movedDir, "objects")));
        var movedFile = At(Assert.Single(Moves(), move => move.Path == "src/b/.git").MovedTo);
        Assert.Equal("gitdir: /elsewhere\n", File.ReadAllText(movedFile));
    }

    /// <summary>
    /// A directory laid out as a git dir (HEAD with objects and refs, or with a commondir) has its HEAD moved aside,
    /// whether it was there at the start, was made whole, or got the last of its names in place; a HEAD made there
    /// again is moved aside again, under another name. The tree's own git dir keeps its HEAD.
    /// </summary>
    [Fact]
    public async Task ADirectoryLaidOutAsAGitDir_HasItsHeadMovedAside()
    {
        Directory.CreateDirectory(At("pre/objects"));
        Directory.CreateDirectory(At("pre/refs"));
        File.WriteAllText(At("pre/HEAD"), "ref: refs/heads/main\n");
        Directory.CreateDirectory(At("src"));
        await StartAsync();
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "pre/HEAD"), "broke the layout there at the start");

        // In a directory that was there: the last name completes the layout.
        File.WriteAllText(At("src/HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(At("src/config"), "[core]\n\tworktree = ..\n");
        Directory.CreateDirectory(At("src/objects"));
        Directory.CreateDirectory(At("src/refs"));
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "src/HEAD"), "broke the layout in src");
        File.WriteAllText(At("src/HEAD"), "ref: refs/heads/main\n");
        await WaitUntilAsync(() => Moves().Count(move => move.Path == "src/HEAD") == 2, "broke it again");
        // Made whole under another name and renamed into place, and by HEAD and a commondir.
        TryGit("init", "-q", "--bare", "made");
        Directory.CreateDirectory(At("entry"));
        File.WriteAllText(At("entry/commondir"), "../..\n");
        File.WriteAllText(At("entry/HEAD"), "ref: refs/heads/main\n");
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "made/HEAD"), "broke the bare repo made whole");
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "entry/HEAD"), "broke the commondir layout");

        foreach (var directory in new[] { "pre", "src", "made", "entry" })
            Assert.False(File.Exists(At($"{directory}/HEAD")));
        var src = Moves().Where(move => move.Path == "src/HEAD").Select(move => move.MovedTo).ToList();
        Assert.Equal(2, src.Distinct().Count());
        Assert.All(src, movedTo => Assert.StartsWith("src/HEAD.pen-quarantine-", movedTo));
        Assert.All(src, movedTo => Assert.True(File.Exists(At(movedTo))));
        Assert.True(File.Exists(At(".git/HEAD")));
    }

    [Fact]
    public async Task NamesLearnedFromEarlierMovesDontLetTheAgentTakeTheNext()
    {
        await StartAsync();
        TryGit("init", "-q", "src/a");
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "src/a/.git"), "moved the first");
        // Moved while git init ran, it may be made and moved again.
        var first = Moves().First(move => move.Path == "src/a/.git").MovedTo;
        var seen = ulong.Parse(first[(first.LastIndexOf('-') + 1)..], System.Globalization.NumberStyles.HexNumber);
        Directory.CreateDirectory(At("src/b"));
        for (var next = seen - 500; next != seen + 500; next++)
            File.WriteAllText(At($"src/b/.git.pen-quarantine-{next:x16}"), "");

        Directory.Move(Path.Combine(Outside("evil"), ".git"), At("src/b/.git"));

        await WaitUntilAsync(() => Moves().Any(move => move.Path == "src/b/.git"), "moved the second");
        Assert.Empty(PlantedDotGits());
        Assert.Empty(Published().OfType<GitNotMovedAside>());
        Assert.Equal(_tree, Git.Run(At("src/b"), "rev-parse", "--show-toplevel").Trim());
    }

    [Fact]
    public async Task TriesAgainToMoveWhatItCouldntMove_ReportingItOnce()
    {
        File.WriteAllText(At(".git.pen-quarantine-0000000000000007"), "taken");
        Directory.CreateDirectory(At("src/a"));
        File.WriteAllText(At("src/a/.git.pen-quarantine-0000000000000007"), "taken");
        await StartAsync(names: new QuarantineNames(() => 7));

        TryGit("init", "-q", "src/a");

        await WaitUntilAsync(() => Published().OfType<GitNotMovedAside>().Any(), "reported it couldn't move it");
        await Task.Delay(TreeScanner.RetryInterval * 3, Cancellation);
        Assert.Equal(
            [new GitNotMovedAside(default, _tree, "src/a/.git", "every name tried for it was taken")],
            Published().OfType<GitNotMovedAside>().Select(notMoved => notMoved with { Time = default }));
        Assert.Contains("src/a/.git", PlantedDotGits());

        File.Delete(At("src/a/.git.pen-quarantine-0000000000000007"));

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal("src/a/.git.pen-quarantine-0000000000000007", Moves().Single().MovedTo);
    }

    /// <summary>While a <c>.git</c> it couldn't move is there, the watcher isn't ready, naming it and why, so Pen
    /// pauses the agent; once it's moved aside, or gone, it's ready again.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IsNotReadyWhileAGitItCouldntMoveIsThere_UntilItsMovedAsideOrGone(bool moved)
    {
        File.WriteAllText(At(".git.pen-quarantine-0000000000000007"), "taken");
        Directory.CreateDirectory(At("src/a"));
        File.WriteAllText(At("src/a/.git.pen-quarantine-0000000000000007"), "taken");
        await StartAsync(names: new QuarantineNames(() => 7));
        var notMoved = WatcherHeartbeat.NotMovedAsideDetail("src/a/.git", "every name tried for it was taken");

        TryGit("init", "-q", "src/a");

        await WaitUntilAsync(() => WatcherDetail() == notMoved, "not ready, naming it");
        await Task.Delay(TreeScanner.RetryInterval * 3, Cancellation);
        Assert.Equal(notMoved, WatcherDetail());
        Assert.False(Host.Services.GetRequiredService<Readiness>().Snapshot().IsReady);

        if (moved)
            File.Delete(At("src/a/.git.pen-quarantine-0000000000000007"));
        else
            Directory.Delete(At("src/a/.git"), recursive: true);

        // The scanner settles the .git, which makes the watcher ready, before it publishes the move.
        await WaitUntilAsync(
            () => Host.Services.GetRequiredService<Readiness>().Snapshot().IsReady && (!moved || Moves().Count > 0),
            "ready once it's settled");
        Assert.Equal(moved ? ["src/a/.git"] : [], Moves().Select(move => move.Path));
        Assert.Empty(PlantedDotGits());
    }

    /// <summary>An empty <c>.git</c> file it couldn't move once its patience ran out gets no patience again: the
    /// watcher stays not ready, naming it, until it's moved aside.</summary>
    [Fact]
    public async Task StaysNotReadyWhileAWaitingGitFileItCouldntMoveIsThere()
    {
        Directory.CreateDirectory(At("sub"));
        File.WriteAllText(At("sub/.git.pen-quarantine-0000000000000007"), "taken");
        await StartAsync(""" "GitFilePatience": "00:00:00.300", """, names: new QuarantineNames(() => 7));
        var notMoved = WatcherHeartbeat.NotMovedAsideDetail("sub/.git", "every name tried for it was taken");

        await using (File.Create(At("sub/.git")))
        {
        }

        await WaitUntilAsync(() => WatcherDetail() == notMoved, "not ready, naming it");
        var changes = WatcherReadiness().Count;
        await Task.Delay(TreeScanner.RetryInterval * 6, Cancellation);
        Assert.Equal(notMoved, WatcherDetail());
        Assert.Equal(changes, WatcherReadiness().Count);

        File.Delete(At("sub/.git.pen-quarantine-0000000000000007"));

        await WaitUntilAsync(
            () => Host.Services.GetRequiredService<Readiness>().Snapshot().IsReady, "ready once it's moved aside");
        Assert.Equal(["sub/.git"], Moves().Select(move => move.Path));
        Assert.Empty(PlantedDotGits());
    }

    /// <summary>A <c>.git</c> it couldn't move while it had no room to look again at one more, past
    /// <see cref="TreeScanner.MaxTracked"/> it couldn't move either, is outstanding too: once those are gone, the
    /// watcher stays not ready, naming it, until a scan of the whole tree finds it moved aside or gone.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaysNotReadyForAGitItCouldntMoveWithNoRoomToLookAgain_UntilItsMovedAsideOrGone(bool moved)
    {
        const string Taken = ".git.pen-quarantine-0000000000000007";
        File.WriteAllText(At(Taken), "taken");
        for (var i = 0; i < TreeScanner.MaxTracked; i++)
        {
            Directory.CreateDirectory(At($"d{i}/.git"));
            File.WriteAllText(At($"d{i}/{Taken}"), "taken");
        }
        Directory.CreateDirectory(At("late"));
        File.WriteAllText(At($"late/{Taken}"), "taken");
        // Notices only as the test reports them, and a clock that stands still until the test moves it, so nothing is
        // looked at again, nor the whole tree scanned, until then.
        var notifier = new ScriptedTreeNotifier();
        var time = new SteppingTimeProvider(TimeSpan.Zero);
        Build(""" "MaxLag": "00:00:10", """, notifier, new QuarantineNames(() => 7), time);
        await Host.StartAsync(Cancellation);
        await WaitUntilAsync(
            () => Published().OfType<GitNotMovedAside>().Count() == TreeScanner.MaxTracked,
            "couldn't move any of them",
            TimeSpan.FromSeconds(60));
        var late = WatcherHeartbeat.NotMovedAsideDetail("late/.git", "every name tried for it was taken");

        Directory.CreateDirectory(At("late/.git"));
        notifier.Notices.Appeared(At("late/.git"));
        await WaitUntilAsync(
            () => Published().OfType<GitNotMovedAside>().Any(notMoved => notMoved.Path == "late/.git"),
            "couldn't move the late one");
        Assert.NotEqual(late, WatcherDetail());
        for (var i = 0; i < TreeScanner.MaxTracked; i++)
        {
            Directory.Delete(At($"d{i}/.git"));
            notifier.Notices.Appeared(At($"d{i}/.git"));
        }

        await WaitUntilAsync(() => WatcherDetail() == late, "not ready, naming the late one", TimeSpan.FromSeconds(60));
        Assert.False(Host.Services.GetRequiredService<Readiness>().Snapshot().IsReady);
        Assert.Equal(["late/.git"], PlantedDotGits());

        if (moved)
            File.Delete(At($"late/{Taken}"));
        else
            Directory.Delete(At("late/.git"));
        time.Advance(TreeScanner.RetryInterval);

        await WaitUntilAsync(
            () => Host.Services.GetRequiredService<Readiness>().Snapshot().IsReady, "ready once it's settled");
        Assert.Equal(moved ? ["late/.git"] : [], Moves().Select(move => move.Path));
        Assert.Empty(PlantedDotGits());
    }

    [Fact]
    public async Task NeverChangesTheModeOfWhatASymlinkSwappedInForADirectoryPointsAt()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "renameat2's RENAME_EXCHANGE is Linux's");
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "root opens a directory its owner can't");
        await StartAsync();
        var target = At(".git/description");
        SetMode(target, "644");
        Directory.CreateDirectory(At("r/d"));
        File.CreateSymbolicLink(At("r/l"), "../.git/description");
        using var directory = Native.OpenDirectoryNoFollow(At("r/d"))!;
        const UnixFileMode Closed = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

        // As the agent: keep the directory one its owner can't open, for the watcher to give it permissions, and
        // keep swapping it with a symlink to a file in the git dir, each swap a notification.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        await Task.Run(
            () =>
            {
                while (DateTime.UtcNow < deadline && ModeOf(target) == (UnixFileMode)Convert.ToInt32("644", 8))
                {
                    Native.SetMode(directory, Closed);
                    SwapNames(At("r/d"), At("r/l"));
                }
            },
            Cancellation);

        Assert.Equal("644", Convert.ToString((int)ModeOf(target), 8));
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "renameat2", SetLastError = true)]
    private static extern int Renameat2(int fromDirectory, string from, int toDirectory, string to, uint flags);

    /// <summary>Swaps what two paths name (Linux's renameat2 with RENAME_EXCHANGE).</summary>
    private static void SwapNames(string first, string second) => Renameat2(-100, first, -100, second, 2);

    [Theory]
    [InlineData("300")] // its owner can search it but not list it
    [InlineData("600")] // its owner can list it but not search it
    [InlineData("000")] // its owner can do neither
    public async Task MovesARepositoryOutOfADirectoryWhosePermissionsHideIt(string mode)
    {
        // Moved in by its parent: moving a directory to another needs write permission on it.
        var hiding = Path.GetDirectoryName(Outside("p", "h", "r"))!;
        SetMode(hiding, mode);
        await StartAsync();

        Directory.Move(Path.GetDirectoryName(hiding)!, At("p"));

        await WaitUntilAsync(() => Moves().Any(move => move.Path == "p/h/r/.git"), "moved the repository");
        if (!Environment.IsPrivilegedProcess)
        {
            const UnixFileMode Search = UnixFileMode.UserRead | UnixFileMode.UserExecute;
            Assert.Equal(Search, ModeOf(At("p/h")) & Search);
        }
        Assert.Empty(PlantedDotGits());
    }

    [Fact]
    public async Task MovesADotGitOutOfADirectoryItsOwnerCantWriteIn()
    {
        var unwritable = Outside("q", "w");
        SetMode(unwritable, "500");
        await StartAsync();

        Directory.Move(Path.GetDirectoryName(unwritable)!, At("q"));

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal(["q/w/.git"], Moves().Select(move => move.Path));
        if (!Environment.IsPrivilegedProcess)
            Assert.True((ModeOf(At("q/w")) & UnixFileMode.UserWrite) != 0);
    }

    // Lost and failed notifications

    [Fact]
    public async Task ScansTheWholeTreeWhenNotificationsFail_AndWatchesAgain()
    {
        var notifier = new ScriptedTreeNotifier();
        await StartAsync(""" "RewatchInterval": "00:00:00.100", """, notifier);

        Plant("src/a");
        await Task.Delay(200, Cancellation);
        Assert.Single(PlantedDotGits());

        notifier.Notices.Failed(new InternalBufferOverflowException());

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal(["src/a/.git"], Moves().Select(move => move.Path));
        await WaitUntilAsync(() => notifier.Started == 2, "watched again");
        Assert.Equal(1, notifier.Running);
    }

    [Fact]
    public async Task ScansTheWholeTreeOnTheClockWhileWatchingCantStart_AndWatchesOnceItCan()
    {
        var notifier = new ScriptedTreeNotifier { Refuses = true };
        Build(""" "RewatchInterval": "00:00:00.100", """, notifier);
        await Host.StartAsync(Cancellation);

        Plant("src/a");

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal(["src/a/.git"], Moves().Select(move => move.Path));
        Assert.True(notifier.Refused >= 2);
        Assert.Equal(0, notifier.Started);
        Assert.False(Host.Services.GetRequiredService<Readiness>().Snapshot().IsReady);

        notifier.Refuses = false;
        await WaitUntilAsync(() => notifier.Started == 1, "watched");
        await WaitUntilAsync(() => Host.Services.GetRequiredService<Readiness>().Snapshot().IsReady, "ready");
        await Task.Delay(300, Cancellation);
        Plant("src/b");
        await Task.Delay(300, Cancellation);
        Assert.Single(PlantedDotGits());
        notifier.Notices.Appeared(At("src/b"));

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal(1, notifier.Started);
        Assert.Equal(1, notifier.Running);
    }

    [Fact]
    public async Task ScansTheWholeTreeOnTheClockWhileWatchingCantStartForATreeItCantFind()
    {
        // FileSystemWatcher's ArgumentException for a directory that isn't there.
        var notifier = new ScriptedTreeNotifier { TreeMissing = true };
        Build(""" "RewatchInterval": "00:00:00.100", """, notifier);
        await Host.StartAsync(Cancellation);

        Plant("src/a");

        await WaitForNoPlantedDotGitAsync();
        Assert.True(notifier.Refused >= 2);
        // Behind all the while: Pen keeps the agent paused while nothing watches the tree.
        // The detail alternates between the unwatched one and the one for the scan on the clock.
        var watcher = Host.Services.GetRequiredService<Readiness>().Snapshot().Components
            .Single(component => component.Component == TreeWatcher.ComponentName);
        Assert.Equal(HealthState.Unhealthy, watcher.State);
        string[] behind = [WatcherHeartbeat.UnwatchedDetail, WatcherHeartbeat.ScanningAllDetail];
        Assert.Contains(watcher.Detail, behind);
    }

    [Fact]
    public async Task ScansTheWholeTreeWhenNoticesWereDropped()
    {
        var notifier = new ScriptedTreeNotifier();
        await StartAsync(""" "MaxPendingNotices": 1024, """, notifier);
        Plant("src/a");

        // Far more than the watcher can handle as fast as they come.
        for (var i = 0; i < 50_000; i++)
            notifier.Notices.Appeared(At($"src/b{i}"));

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal(["src/a/.git"], Moves().Select(move => move.Path));
        Assert.Equal(1, notifier.Started);
    }

    [Fact]
    public async Task ReportsItselfBehindWhilePartOfTheTreeCantBeWatched_ScanningAllOfItOnTheClock()
    {
        for (var i = 0; i < 10; i++)
            Directory.CreateDirectory(At($"src/d{i}"));
        // Reports nothing on its own: what the watcher finds, a scan finds.
        var notifier = new LimitedTreeNotifier(new ScriptedTreeNotifier()) { Limit = 4 };
        Build(""" "RewatchInterval": "00:00:00.100", """, notifier);
        await Host.StartAsync(Cancellation);
        await WaitUntilAsync(() => WatcherReadiness().Count > 0, "served");
        Assert.Equal($"watcher is Unhealthy: {WatcherHeartbeat.PartlyWatchedDetail}", WatcherReadiness()[0]);

        Plant("src/d9/evil");

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal(["src/d9/evil/.git"], Moves().Select(move => move.Path));
        Assert.DoesNotContain("watcher is Ready", WatcherReadiness());

        notifier.Limit = int.MaxValue;
        await WaitUntilAsync(() => Host.Services.GetRequiredService<Readiness>().Snapshot().IsReady, "ready");
    }

    // Directories moved within the tree, out of it and into it

    [Fact]
    public async Task NamesARepositoryMadeInADirectoryMovedWithinTheTree_ByWhereItIsNow()
    {
        Directory.CreateDirectory(At("a/b/c"));
        await StartAsync();

        Directory.Move(At("a"), At("z"));
        TryGit("init", "-q", "z/b/c/evil");

        await WaitForNoPlantedDotGitAsync();
        Assert.Equal(["z/b/c/evil/.git"], Moves().Select(move => move.Path).Distinct());
    }

    [Fact]
    public async Task LeavesWhatsMadeInADirectoryMovedOutOfTheTree_AndMovesItOnceTheDirectoryIsBack()
    {
        Directory.CreateDirectory(At("a/b"));
        var outside = _dir.Sub("outside");
        await StartAsync();

        Directory.Move(At("a"), Path.Combine(outside, "a"));
        Git.Run(Path.Combine(outside, "a", "b"), "init", "-q");
        // A marker after it: once that's moved, what came before it was read.
        TryGit("init", "-q", "marker");
        await WaitUntilAsync(() => Moves().Any(move => move.Path == "marker/.git"), "moved the marker");
        Assert.True(Directory.Exists(Path.Combine(outside, "a", "b", ".git")));

        Directory.Move(Path.Combine(outside, "a"), At("back"));

        await WaitForNoPlantedDotGitAsync();
        // Git may make the marker's .git again once it's moved, and that's moved too.
        Assert.Equal(
            ["back/b/.git", "marker/.git"], Moves().Select(move => move.Path).Distinct().Order(StringComparer.Ordinal));
    }

    // Falling behind

    [Fact]
    public async Task ReportsItselfBehindWhileItScansTheWholeTree_AndReadyOnceItsDone()
    {
        var notifier = new ScriptedTreeNotifier();
        await StartAsync(notifier: notifier);
        Plant("src/a");

        notifier.Notices.Failed(new InternalBufferOverflowException());

        await WaitForNoPlantedDotGitAsync();
        await WaitUntilAsync(() => WatcherReadiness().Count >= 3, "ready again");
        var reported = WatcherReadiness()[..3];
        Assert.Equal(["watcher is Ready", "watcher is Ready"], [reported[0], reported[2]]);
        // Behind from the failure, or from the scan if the loop turns to it before the heartbeat's timer sees that.
        string[] behind = [WatcherHeartbeat.FailedDetail, WatcherHeartbeat.ScanningAllDetail];
        Assert.Contains(reported[1], behind.Select(detail => $"watcher is Unhealthy: {detail}"));
    }

    [Fact]
    public async Task ReportsItselfBehindWhileALookAgainOnTheClockIsOverdue_AndReadyOnceItsDone()
    {
        var library = Git.Repo(Path.Combine(_dir.Path, "library"));
        Git.Run(_tree, "-c", "protocol.file.allow=always", "submodule", "add", "-q", library, "sub");
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        await StartAsync(notifier: new ScriptedTreeNotifier(), time: time);

        // The kept .git file's check is due in 250 ms; the watcher wakes for it to find it 1.75 s late.
        time.Jump(TimeSpan.FromSeconds(2));

        await WaitUntilAsync(() => WatcherReadiness().Count >= 3, "ready again");
        Assert.Equal(
            [
                "watcher is Ready",
                "watcher is Unhealthy: behind: looking again on the clock is overdue",
                "watcher is Ready",
            ],
            WatcherReadiness());
        Assert.Equal(["sub/.git"], PlantedDotGits());
    }

    [Fact]
    public async Task ReportsItselfBehindWhileANoticeWaitsTooLong_AndReadyOnceItsHandled()
    {
        for (var i = 0; i < 3000; i++)
            Directory.CreateDirectory(At($"big/{i}"));
        var notifier = new ScriptedTreeNotifier();
        // Each read of the clock moves it a millisecond, so a long scan takes long by it however fast it runs.
        await StartAsync(
            """ "MaxLag": "00:00:00.100", """, notifier, time: new SteppingTimeProvider(TimeSpan.FromMilliseconds(1)));
        Plant("evil");

        notifier.Notices.Appeared(At("big"));
        notifier.Notices.Appeared(At("evil/.git"));

        await WaitForNoPlantedDotGitAsync();
        await WaitUntilAsync(() => WatcherReadiness().Count >= 3, "ready again");
        Assert.Equal(
            ["watcher is Ready", "watcher is Unhealthy: behind: notifications are waiting", "watcher is Ready"],
            WatcherReadiness());
    }

    [Fact]
    public async Task ReportsItselfBehindWhileItHandlesOneNoticeTooLong_WithNothingElseWaiting()
    {
        for (var i = 0; i < 3000; i++)
            Directory.CreateDirectory(At($"big/{i}"));
        var notifier = new ScriptedTreeNotifier();
        // Each read of the clock moves it a millisecond, so a long scan takes long by it however fast it runs.
        await StartAsync(
            """ "MaxLag": "00:00:00.100", """, notifier, time: new SteppingTimeProvider(TimeSpan.FromMilliseconds(1)));
        Plant("big/2999/evil");

        // A directory moved in whole: one notice, and a scan of all of it.
        notifier.Notices.Appeared(At("big"));

        await WaitForNoPlantedDotGitAsync();
        await WaitUntilAsync(() => WatcherReadiness().Count >= 3, "ready again");
        Assert.Equal(
            ["watcher is Ready", "watcher is Unhealthy: behind: notifications are waiting", "watcher is Ready"],
            WatcherReadiness());
    }

    [Fact]
    public async Task ReportsItselfBehindWhileNotificationsAreHeldUp_AndReadyOnceTheyComeThrough()
    {
        var notifier = new ScriptedTreeNotifier();
        await StartAsync(""" "MaxLag": "00:00:00.100", """, notifier);

        // Nothing waits and nothing is being done, but what the notifier would report doesn't come through.
        notifier.HoldsCanaries = true;
        await WaitUntilAsync(() => WatcherReadiness().Count >= 2, "behind");
        notifier.HoldsCanaries = false;

        await WaitUntilAsync(() => WatcherReadiness().Count >= 3, "ready again");
        Assert.Equal(
            ["watcher is Ready", "watcher is Unhealthy: behind: notifications are held up", "watcher is Ready"],
            WatcherReadiness());
    }

    [Fact]
    public async Task CountsNoCanaryWhileWatchingCantStart()
    {
        var notifier = new ScriptedTreeNotifier { Refuses = true, HoldsCanaries = true };
        Build(""" "MaxLag": "00:00:00.100", "RewatchInterval": "00:00:00.500", """, notifier);
        await Host.StartAsync(Cancellation);
        await WaitUntilAsync(() => WatcherReadiness().Count > 0, "served");

        await Task.Delay(300, Cancellation);

        Assert.DoesNotContain(WatcherReadiness(), change => change.Contains("held up", StringComparison.Ordinal));
        Assert.Contains($"watcher is Unhealthy: {WatcherHeartbeat.UnwatchedDetail}", WatcherReadiness());
    }

    [Fact]
    public async Task ReportsItselfBehindOnceServing_WhenANoticeWaitedTooLongDuringTheFirstScan()
    {
        for (var i = 0; i < 3000; i++)
            Directory.CreateDirectory(At($"big/{i}"));
        // A notice queued as watching starts waits out the first scan, which takes long by a clock that moves a
        // millisecond each time it's read.
        var notifier = new ScriptedTreeNotifier { OnWatch = notices => notices.Appeared(At("big/0")) };

        await StartAsync(
            """ "MaxLag": "00:00:00.100", """, notifier, time: new SteppingTimeProvider(TimeSpan.FromMilliseconds(1)));

        Assert.Equal("watcher is Unhealthy: behind: notifications are waiting", WatcherReadiness()[0]);
        Assert.Equal("watcher is Ready", WatcherReadiness()[^1]);
    }

    /// <summary>Gets each change of the watcher's readiness logged so far, in order.</summary>
    private List<string> WatcherReadiness() =>
        [.. _readinessLog.Messages.Where(message => message.StartsWith("watcher is ", StringComparison.Ordinal))];

    /// <summary>Gets what the watcher last said of its readiness, if anything.</summary>
    private string? WatcherDetail() =>
        Host.Services.GetRequiredService<Readiness>().Snapshot().Components
            .Single(component => component.Component == TreeWatcher.ComponentName).Detail;

    // Readiness, stopping and events

    [Fact]
    public async Task ReportsReady_AndStopsCleanly()
    {
        var notifier = new ScriptedTreeNotifier();
        await StartAsync(notifier: notifier);

        Assert.Contains(
            new ComponentHealth(TreeWatcher.ComponentName, HealthState.Ready, null),
            Host.Services.GetRequiredService<Readiness>().Snapshot().Components);

        await Host.StopAsync(Cancellation).WaitAsync(Patience, Cancellation);
        Assert.Equal(0, notifier.Running);
    }

    [Fact]
    public async Task FailsWhenTheTreeIsntThere()
    {
        Directory.Delete(_tree, recursive: true);
        Build(notifier: new ScriptedTreeNotifier());

        await Host.StartAsync(Cancellation);

        var readiness = Host.Services.GetRequiredService<Readiness>();
        await WaitUntilAsync(
            () => readiness.Snapshot().Components.Any(
                component => component is { Component: TreeWatcher.ComponentName, State: HealthState.Unhealthy }),
            "reported the watcher unhealthy");
        await Assert.ThrowsAnyAsync<IOException>(() => Host.StopAsync(Cancellation));
        Host.Dispose();
        _host = null;
    }

    [Fact]
    public void TheMoveEventsAreSentAsData()
    {
        var time = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        ProxyEvent moved = new GitMovedAside(time, "/work/p", "src/a/.git", "src/a/.git.pen-quarantine-1");
        ProxyEvent notMoved = new GitNotMovedAside(time, "/work/p", "src/b/.git", "permission was denied");

        var movedJson = JsonSerializer.Serialize(moved, ControlJson.Default.ProxyEvent);
        var notMovedJson = JsonSerializer.Serialize(notMoved, ControlJson.Default.ProxyEvent);

        Assert.Equal(
            """
            {"kind":"git-moved-aside","time":"2026-12-09T12:00:00+00:00","tree":"/work/p","path":"src/a/.git",
            "movedTo":"src/a/.git.pen-quarantine-1"}
            """.ReplaceLineEndings(""),
            movedJson);
        Assert.Equal(
            """
            {"kind":"git-not-moved-aside","time":"2026-12-09T12:00:00+00:00","tree":"/work/p","path":"src/b/.git",
            "reason":"permission was denied"}
            """.ReplaceLineEndings(""),
            notMovedJson);
        Assert.Equal(moved, JsonSerializer.Deserialize(movedJson, ControlJson.Default.ProxyEvent));
        Assert.Equal(notMoved, JsonSerializer.Deserialize(notMovedJson, ControlJson.Default.ProxyEvent));
    }
}
