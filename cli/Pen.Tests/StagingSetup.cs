using System.Diagnostics;
using System.Security.Cryptography;
using Pen.Homes;

namespace Pen.Tests;

/// <summary>
/// A temp dir with a host (HOME inside it), a seed, a project with a runtime dir, and somewhere to stage sources of a
/// sandbox home into, for the tests of <see cref="SeedStaging"/>.
/// </summary>
/// <remarks>Every file, link and FIFO here is in the temp dir, and every link points inside it.</remarks>
internal sealed class StagingSetup : IDisposable
{
    private int _staged;

    public StagingSetup(string projectName = "repo")
    {
        Host = Temp.Host();
        Seed = Host.SeedDir;
        Directory.CreateDirectory(Seed);
        Project = Temp.Sub("work", projectName);
        RuntimeDir = Host.GetRuntimeDir("pen-repo-0123abcd");
        Directory.CreateDirectory(Path.Combine(RuntimeDir, "sessions"));
        ProjectRuntime.WriteProjectDir(RuntimeDir, Project);
        Temp.Sub("staged");
    }

    public TempDir Temp { get; } = new();

    public HostEnv Host { get; }

    public string Seed { get; }

    public string Project { get; }

    public string RuntimeDir { get; }

    /// <summary>Gets the directory the last staging made.</summary>
    public string Destination { get; private set; } = "";

    /// <summary>Stages the seed into a new directory, calling <paramref name="opened"/> as each file is opened
    /// (<see cref="SeedStaging.Opened"/>).</summary>
    public SeedStagingResult Stage(SeedLimits? limits = null, Action<string>? opened = null) =>
        Staging(limits, opened).StageSeed(NextDestination(HomeLayer.Seed));

    /// <summary>Stages the paths <paramref name="entries"/> select from the home into a new directory.</summary>
    public SeedStagingResult Inherit(params string[] entries) => Inherit(null, entries);

    /// <summary>Stages the paths <paramref name="entries"/> select, as user config would, within
    /// <paramref name="limits"/>.</summary>
    public SeedStagingResult Inherit(SeedLimits? limits, params string[] entries) =>
        Staging(limits).StageInherited(Select(entries), NextDestination(HomeLayer.Inherited));

    /// <summary>Stages the paths <paramref name="entries"/> select, calling <paramref name="opened"/> as each file is
    /// opened (<see cref="SeedStaging.Opened"/>).</summary>
    public SeedStagingResult InheritWatching(Action<string> opened, params string[] entries) =>
        Staging(null, opened).StageInherited(Select(entries), NextDestination(HomeLayer.Inherited));

    /// <summary>Makes a <see cref="SeedStaging"/> as <see cref="Stage"/> and <see cref="Inherit(string[])"/> do.
    /// </summary>
    public SeedStaging NewStaging() => Staging(null);

    /// <summary>Gets a new directory to stage into.</summary>
    public string NewDestination(HomeLayer layer) => NextDestination(layer);

    /// <summary>Parses <paramref name="entries"/> as <c>[home].inherit</c> does.</summary>
    public static IReadOnlyList<HomeSelection> Select(params string[] entries) =>
        [.. entries.Select(entry => HomeSelection.TryParse(entry, out var selection, out var problem)
            ? selection
            : throw new ArgumentException(problem, nameof(entries)))];

    /// <summary>Gets a path in the last staged directory.</summary>
    public string Staged(string relative) => Path.Combine(Destination, relative);

    /// <summary>Writes a file below the temp dir, with any missing parents.</summary>
    public string Write(string relative, string text)
    {
        var path = Path.Combine(Temp.Path, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>Writes a file in the seed.</summary>
    public string WriteSeed(string relative, string text) =>
        Write(Path.GetRelativePath(Temp.Path, Path.Combine(Seed, relative)), text);

    /// <summary>Writes a file in the user's home.</summary>
    public string WriteHome(string relative, string text) =>
        Write(Path.GetRelativePath(Temp.Path, Path.Combine(Host.Home, relative)), text);

    /// <summary>Makes a symlink at <paramref name="link"/> (in the seed unless absolute) holding
    /// <paramref name="target"/>.</summary>
    public void Link(string link, string target)
    {
        var path = Path.IsPathRooted(link) ? link : Path.Combine(Seed, link);
        Assert.StartsWith(Temp.Path + "/", path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.CreateSymbolicLink(path, target);
    }

    /// <summary>Makes a symlink in the user's home holding <paramref name="target"/>.</summary>
    public void LinkHome(string link, string target) => Link(Path.Combine(Host.Home, link), target);

    /// <summary>Tells whether the temp dir's file system finds a name under another case.</summary>
    public bool FoldsCase()
    {
        var probe = Path.Combine(Temp.Path, "case-probe");
        File.WriteAllText(probe, "");
        try
        {
            return File.Exists(Path.Combine(Temp.Path, "CASE-PROBE"));
        }
        finally
        {
            File.Delete(probe);
        }
    }

    /// <summary>Gets every entry below <paramref name="dir"/> with what it holds, its mode and its times, never
    /// following a symlink, to show staging changed none of them.</summary>
    public static SortedDictionary<string, string> Fingerprint(string dir)
    {
        SortedDictionary<string, string> found = new(StringComparer.Ordinal);
        foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions
                 {
                     RecurseSubdirectories = true,
                     AttributesToSkip = 0,
                     IgnoreInaccessible = true,
                 }))
        {
            var status = Native.Stat(entry.FullName, follow: false);
            var content = entry is FileInfo && status is { IsRegularFile: true }
                ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(entry.FullName)))
                : entry.LinkTarget ?? "";
            found[Path.GetRelativePath(dir, entry.FullName)] =
                $"{content} {status?.Permissions} {status?.ModifiedTime} {status?.ChangedTime}";
        }
        return found;
    }

    public static void HardLink(string existing, string path)
    {
        var result = Process.RunAndCaptureText(new ProcessStartInfo("ln", [existing, path])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        Assert.Equal(0, result.ExitStatus.ExitCode);
    }

    public static void MkFifo(string path)
    {
        var result = Process.RunAndCaptureText(
            new ProcessStartInfo("mkfifo", [path]) { RedirectStandardOutput = true, RedirectStandardError = true });
        Assert.Equal(0, result.ExitStatus.ExitCode);
    }

    /// <summary>Fails instead of hanging the suite if staging blocks (opening a FIFO, say, or following a loop).
    /// </summary>
    public static T Within10s<T>(Func<T> f)
    {
        var task = Task.Factory.StartNew(f, TaskCreationOptions.LongRunning);
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "staging blocked or didn't end");
        return task.Result;
    }

    public void Dispose()
    {
        // A test may leave a directory shut.
        Open(Temp.Path);
        Temp.Dispose();
    }

    /// <summary>Opens every directory below <paramref name="dir"/> to its owner, never following a symlink.</summary>
    private static void Open(string dir)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
        {
            if (Native.Stat(entry, follow: false) is not { IsDirectory: true, IsSymlink: false })
                continue;
            File.SetUnixFileMode(entry, (UnixFileMode)0b111_000_000);
            Open(entry);
        }
    }

    private SeedStaging Staging(SeedLimits? limits, Action<string>? opened = null) =>
        new(Host, SandboxTrees.Find(Host), limits ?? SeedLimits.Default) { Opened = opened };

    private string NextDestination(HomeLayer layer) =>
        Destination = Path.Combine(Temp.Path, "staged", $"{layer}-{++_staged}");
}
