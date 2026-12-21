using System.Text;
using Pen.Homes;

namespace Pen.Tests;

/// <summary>A real sandbox home in a temp dir, in its runtime dir as Pen keeps it, with staged layers to refresh it
/// from, for the tests of the I/O that applies plans.</summary>
internal sealed class HomeDisk : IDisposable
{
    public const string Key = "pen-proj-0123abcd";

    private readonly TempDir _temp = new();
    private int _staged;

    public HomeDisk()
    {
        var user = _temp.Sub("user");
        Host = new HostEnv(user, Native.GetUid(), Native.GetGid(), Path.Combine(user, ".nuget", "packages"));
        Directory.CreateDirectory(HomeDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public HostEnv Host { get; }

    /// <summary>Gets a directory in the temp dir outside the home, for symlinks to lead to.</summary>
    public string Outside => _temp.Sub("outside");

    public string RuntimeDir => Host.GetRuntimeDir(Key);

    public string HomeDir => Host.GetSandboxHomeDir(Key);

    public string ManifestPath => Path.Combine(RuntimeDir, HomeRefresher.ManifestName);

    public string PendingPath => Path.Combine(RuntimeDir, HomeRefresher.PendingName);

    public HomeManifest Manifest => HomeManifest.Parse(File.ReadAllBytes(ManifestPath));

    public HomeRefresher Refresher => new(Host, Key);

    public StagedDir Stage(HomeLayer layer) => new(layer, _temp.Sub("staged", $"{layer}-{++_staged}"));

    /// <summary>Gets one layer for each, those not given confirmed empty.</summary>
    public static IReadOnlyList<StagedLayer> AllLayers(IEnumerable<StagedLayer> given)
    {
        List<StagedLayer> layers = [.. given];
        foreach (var layer in Enum.GetValues<HomeLayer>())
        {
            if (layers.All(staged => staged.Layer != layer))
                layers.Add(StagedLayer.Empty(layer));
        }
        return layers;
    }

    public HomeUpdateResult Refresh(params StagedLayer[] layers) => Refresher.Refresh(AllLayers(layers));

    public HomeUpdateResult Reset(string path, params StagedLayer[] layers) =>
        Refresher.Reset(AllLayers(layers), path);

    /// <summary>Plans a refresh as Pen would, saves its pending record, and makes only its first
    /// <paramref name="made"/> actions, as a Pen killed then would leave it.</summary>
    public HomePlan Interrupt(int made, params StagedLayer[] layers)
    {
        var plan = Plan(layers);
        File.WriteAllBytes(PendingPath, HomePendingRecord.For(plan).Format());
        var applied = Apply(plan.Actions.Take(made), layers);
        Assert.Empty(applied.Warnings);
        return plan;
    }

    /// <summary>Plans a refresh as Pen would, changing nothing.</summary>
    public HomePlan Plan(params StagedLayer[] layers)
    {
        var sources = new HomeSources(AllLayers(layers).Select(layer => layer.Snapshot));
        Assert.True(PinnedHome.TryOpen(RuntimeDir, out var home, out _));
        using (home)
        {
            var manifest = File.Exists(ManifestPath) ? Manifest : HomeManifest.Empty(home.Identity);
            var observed = HomeScanner.Observe(home, HomePlanner.ListIncomingPaths(manifest, sources));
            return new HomePlanner(manifest, sources, observed).PlanRefresh();
        }
    }

    /// <summary>Makes <paramref name="actions"/> as Pen would, calling <paramref name="looked"/> with each once it's
    /// found to hold what it was planned over, just before it's made.</summary>
    public HomeApplyResult Apply(
        IEnumerable<HomeAction> actions,
        StagedLayer[] layers,
        Action<HomeAction>? looked = null)
    {
        Assert.True(PinnedHome.TryOpen(RuntimeDir, out var home, out _));
        using (home)
            return new HomeApplier(home, AllLayers(layers)) { Looked = looked }.Apply(actions);
    }

    public ManagedEntry? Entry(string path) => Manifest.Entries.FirstOrDefault(entry => entry.Path == path);

    public string At(string path) => Path.Combine(HomeDir, path);

    public void Write(string path, string content, bool executable = false)
    {
        var full = At(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        File.SetUnixFileMode(full, executable ? (UnixFileMode)0b111_101_101 : (UnixFileMode)0b110_100_100);
    }

    /// <summary>Saves <paramref name="content"/> at <paramref name="path"/> as many tools do: into a new file beside
    /// it, renamed over it.</summary>
    public void SaveByRename(string path, string content)
    {
        var full = At(path);
        var mode = File.GetUnixFileMode(full);
        var temporary = full + ".tmp";
        File.WriteAllText(temporary, content);
        File.SetUnixFileMode(temporary, mode);
        File.Move(temporary, full, overwrite: true);
    }

    /// <summary>Reads a regular file in the home, never through a symlink.</summary>
    public string? Read(string path)
    {
        var full = At(path);
        return Native.Stat(full, follow: false) is { IsRegularFile: true } ? File.ReadAllText(full) : null;
    }

    public bool IsExecutable(string path) => (File.GetUnixFileMode(At(path)) & UnixFileMode.UserExecute) != 0;

    /// <summary>Lists everything in the home with each file's content, never following a symlink.</summary>
    public SortedDictionary<string, string> Snapshot()
    {
        SortedDictionary<string, string> found = new(StringComparer.Ordinal);
        foreach (var entry in new DirectoryInfo(HomeDir).EnumerateFileSystemInfos("*", new EnumerationOptions
                 {
                     RecurseSubdirectories = true,
                     AttributesToSkip = 0,
                     IgnoreInaccessible = true,
                 }))
        {
            var relative = Path.GetRelativePath(HomeDir, entry.FullName);
            found[relative] = entry switch
            {
                _ when entry.LinkTarget is { } target => "-> " + target,
                DirectoryInfo => "/",
                FileInfo file when Native.Stat(file.FullName, follow: false) is { IsRegularFile: true } =>
                    File.ReadAllText(file.FullName),
                _ => "special",
            };
        }
        return found;
    }

    public static void MakeFifo(string path)
    {
        var made = Proc.Capture("mkfifo", [path]);
        Assert.True(made.ExitStatus.ExitCode == 0, made.StandardError);
    }

    public void Dispose()
    {
        // A test may leave a directory shut.
        foreach (var directory in Directory.EnumerateDirectories(_temp.Path, "*", new EnumerationOptions
                 {
                     RecurseSubdirectories = true,
                     IgnoreInaccessible = true,
                     AttributesToSkip = 0,
                 }))
        {
            if (Native.Stat(directory, follow: false) is { IsDirectory: true, IsSymlink: false })
                File.SetUnixFileMode(directory, (UnixFileMode)0b111_000_000);
        }
        _temp.Dispose();
    }
}

/// <summary>A layer being staged into a directory of its own.</summary>
internal sealed class StagedDir(HomeLayer layer, string directory)
{
    private readonly Dictionary<string, SourceProblem> _problems = new(StringComparer.Ordinal);

    public string Directory => directory;

    public string At(string path) => Path.Combine(directory, path);

    public StagedDir File(string path, string content, bool executable = false)
    {
        var full = At(path);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        System.IO.File.WriteAllBytes(full, Encoding.UTF8.GetBytes(content));
        System.IO.File.SetUnixFileMode(full,
            executable ? (UnixFileMode)0b111_101_101 : (UnixFileMode)0b110_100_100);
        return this;
    }

    public StagedDir Dir(string path)
    {
        System.IO.Directory.CreateDirectory(At(path));
        return this;
    }

    public StagedDir Problem(string path, SourceProblem problem)
    {
        _problems[path] = problem;
        return this;
    }

    public StagedLayer Read() => StagedLayer.Read(layer, directory, _problems);
}
