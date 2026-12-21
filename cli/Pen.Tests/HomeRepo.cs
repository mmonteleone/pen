using Pen.Homes;

namespace Pen.Tests;

/// <summary>A repo with its runtime dir and sandbox home as a session's start leaves them, a seed to change, and
/// what pen home --explain and pen home reset print, for their tests.</summary>
internal sealed class HomeRepo : IDisposable
{
    private readonly TempDir _t = new();

    public HomeRepo()
    {
        TempDir = _t.Sub("tmp");
        Host = _t.Host() with { Variables = new Dictionary<string, string> { ["TMPDIR"] = TempDir } };
        Project = Project.Resolve(Git.Repo(_t.Sub("repo")), Host);
        ProjectRuntime.EnsureRuntimeDir(Host, Project);
        SessionRunner.EnsureSandboxHome(Host, Project.Key);
    }

    public HostEnv Host { get; }

    public Project Project { get; }

    /// <summary>Gets the host's temp dir (TMPDIR), where pen home --explain stages the sources.</summary>
    public string TempDir { get; }

    public string RuntimeDir => Host.GetRuntimeDir(Project.Key);

    public string Home => Host.GetSandboxHomeDir(Project.Key);

    public string ManifestPath => Path.Combine(RuntimeDir, HomeRefresher.ManifestName);

    public HomeManifest Manifest => HomeManifest.Parse(File.ReadAllBytes(ManifestPath));

    public ManagedEntry? Entry(string path) => Manifest.Entries.FirstOrDefault(entry => entry.Path == path);

    public string? ReadHome(string relative)
    {
        var path = Path.Combine(Home, relative);
        return File.Exists(path) ? File.ReadAllText(path) : null;
    }

    public void WriteHome(string relative, string text)
    {
        var path = Path.Combine(Home, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    public string WriteSeed(string relative, string text)
    {
        var path = Path.Combine(Host.SeedDir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    public void WriteUserConfig(string text)
    {
        Directory.CreateDirectory(Host.ConfigDir);
        File.WriteAllText(Host.UserConfigPath, text);
    }

    /// <summary>Refreshes the home as an idle start does, with no writers left.</summary>
    public void Refresh(IReadOnlyList<HomeSelection>? inherit = null)
    {
        var outcome = new HomeAdmission(Host, Project.Key, inherit ?? []) { ListWriters = _ => [] }.RefreshIfIdle();
        Assert.Equal(HomeAdmissionOutcome.Refreshed, outcome);
    }

    /// <summary>An open session, as a start publishes it: its compose.yaml written, with a gate.</summary>
    public SessionDir OpenSession(string id)
    {
        var session = new SessionDir(Project.Key, Path.Combine(RuntimeDir, "sessions", id));
        Directory.CreateDirectory(session.Path);
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={Project.Dir}\nPEN_PROJECT={Project.Key}\n");
        File.WriteAllText(session.AttachGateFile, "");
        File.WriteAllText(session.ComposeFile, "stack");
        return session;
    }

    /// <summary>Lists every entry under <paramref name="root"/> with its mode, and a file's bytes, never following a
    /// symlink: two equal snapshots mean nothing there changed, but for what's in a lock file.</summary>
    public static SortedDictionary<string, string> Snapshot(string root)
    {
        SortedDictionary<string, string> found = new(StringComparer.Ordinal);
        if (!Directory.Exists(root))
            return found;
        foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos("*", new EnumerationOptions
                 {
                     RecurseSubdirectories = true,
                     AttributesToSkip = 0,
                     IgnoreInaccessible = false,
                 }))
        {
            var relative = Path.GetRelativePath(root, entry.FullName);
            var mode = entry.UnixFileMode;
            found[relative] = entry switch
            {
                _ when entry.LinkTarget is { } target => "-> " + target,
                DirectoryInfo => $"{mode} /",
                // A lock file a test holds can't be opened by .NET, which locks what it opens; only its size counts.
                FileInfo { Extension: ".lock" } file => $"{mode} lock {file.Length}",
                _ => $"{mode} {Convert.ToHexString(File.ReadAllBytes(entry.FullName))}",
            };
        }
        return found;
    }

    /// <summary>Runs <paramref name="run"/>, capturing what it writes to stdout and stderr.</summary>
    public static (int Code, string Stdout, string Stderr) Capture(Func<int> run)
    {
        var (stdout, stderr) = (Console.Out, Console.Error);
        var (output, errors) = (new StringWriter(), new StringWriter());
        Console.SetOut(output);
        Console.SetError(errors);
        try
        {
            var code = Program.RunGuarded(run);
            return (code, output.ToString(), errors.ToString());
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }

    public void Dispose() => _t.Dispose();
}
