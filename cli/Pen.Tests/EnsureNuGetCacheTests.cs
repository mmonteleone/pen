namespace Pen.Tests;

/// <summary>
/// A session's start creates the NuGet cache and scratch dirs every sandbox shares, mode 700, under ~/.cache/pen,
/// keeps ~/.cache/pen out of backups when it creates it, refuses a symlink or anything but a directory at the
/// components Pen owns, and leaves ~/.cache itself, which may be the user's symlink, as it is.
/// </summary>
/// <remarks>
/// The backup exclusion is a recording stand-in, never tmutil. Runs alone: some facts capture the process's stderr.
/// </remarks>
[Collection(nameof(LockAndProcessTests))]
public class EnsureNuGetCacheTests
{
    private const UnixFileMode Mode700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private const UnixFileMode PermissionBits = (UnixFileMode)0b111_111_111;

    /// <summary>The components Pen owns, under the home, from ~/.cache/pen down.</summary>
    public static TheoryData<string> OwnComponents =>
        [".cache/pen", ".cache/pen/nuget", ".cache/pen/nuget/packages", ".cache/pen/nuget/scratch"];

    /// <summary>A host whose backup exclusion records each dir it's asked to exclude, then gives the problem.</summary>
    private static HostEnv Recording(TempDir t, List<string> excluded, string? problem = null) =>
        t.Host() with
        {
            ExcludeFromBackups = dir =>
            {
                excluded.Add(dir);
                return problem;
            },
        };

    private static string CapturingStderr(Action action)
    {
        var stderr = Console.Error;
        var captured = new StringWriter();
        Console.SetError(captured);
        try { action(); }
        finally { Console.SetError(stderr); }
        return captured.ToString();
    }

    [Fact]
    public void TheDirsAreUnderTheUsersCacheDir()
    {
        using var t = new TempDir();
        var host = t.Host();

        Assert.Equal(Path.Combine(host.Home, ".cache", "pen"), host.CacheRoot);
        Assert.Equal(Path.Combine(host.Home, ".cache", "pen", "nuget", "packages"), host.NuGetCacheDir);
        Assert.Equal(Path.Combine(host.Home, ".cache", "pen", "nuget", "scratch"), host.NuGetScratchDir);
    }

    [Fact]
    public void TheHostsNuGetFolderIsntTheSharedCache()
    {
        using var t = new TempDir();
        var host = t.Host();

        Assert.NotEqual(host.NuGetPackages, host.NuGetCacheDir);
        Assert.False(PathChecks.IsInside(host.CacheRoot, host.NuGetPackages));
    }

    [Fact]
    public void MissingDirs_AreCreatedMode700_AndPensCacheIsExcludedFromBackups()
    {
        using var t = new TempDir();
        List<string> excluded = [];
        var host = Recording(t, excluded);

        var stderr = CapturingStderr(() => SessionRunner.EnsureNuGetCache(host));

        foreach (var dir in new[]
            { host.CacheRoot, Path.GetDirectoryName(host.NuGetCacheDir)!, host.NuGetCacheDir, host.NuGetScratchDir })
        {
            Assert.True(Directory.Exists(dir), dir);
            Assert.False(PathChecks.IsLink(dir), dir);
            Assert.Equal(Mode700, File.GetUnixFileMode(dir) & PermissionBits);
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(host.NuGetCacheDir));
        Assert.Empty(Directory.EnumerateFileSystemEntries(host.NuGetScratchDir));
        Assert.Equal([host.CacheRoot], excluded);
        Assert.Equal("", stderr);
    }

    [Fact]
    public void AMissingUsersCacheDir_IsCreated()
    {
        using var t = new TempDir();
        List<string> excluded = [];
        var host = Recording(t, excluded);
        Assert.False(Path.Exists(Path.Combine(host.Home, ".cache")));

        SessionRunner.EnsureNuGetCache(host);

        Assert.True(Directory.Exists(host.NuGetScratchDir));
        Assert.Equal([host.CacheRoot], excluded);
    }

    [Fact]
    public void AnExistingCache_IsLeftAsItIs_AndNotExcludedAgain()
    {
        using var t = new TempDir();
        List<string> excluded = [];
        var host = Recording(t, excluded);
        Directory.CreateDirectory(host.NuGetCacheDir);
        Directory.CreateDirectory(host.NuGetScratchDir);
        var package = Path.Combine(host.NuGetCacheDir, "humanizer.core");
        Directory.CreateDirectory(package);
        var modes = new[] { host.CacheRoot, host.NuGetCacheDir, host.NuGetScratchDir }
            .Select(File.GetUnixFileMode).ToList();

        SessionRunner.EnsureNuGetCache(host);

        Assert.Equal([package], Directory.EnumerateFileSystemEntries(host.NuGetCacheDir));
        Assert.Equal(modes,
            new[] { host.CacheRoot, host.NuGetCacheDir, host.NuGetScratchDir }.Select(File.GetUnixFileMode));
        Assert.Empty(excluded);
    }

    [Fact]
    public void AMissingLeaf_UnderAnExistingRoot_IsCreated_WithoutExcludingAgain()
    {
        using var t = new TempDir();
        List<string> excluded = [];
        var host = Recording(t, excluded);
        Directory.CreateDirectory(host.NuGetCacheDir);

        SessionRunner.EnsureNuGetCache(host);

        Assert.True(Directory.Exists(host.NuGetScratchDir));
        Assert.Equal(Mode700, File.GetUnixFileMode(host.NuGetScratchDir) & PermissionBits);
        Assert.Empty(excluded);
    }

    [Fact]
    public void AFailedExclusion_OnlyWarns()
    {
        using var t = new TempDir();
        List<string> excluded = [];
        var host = Recording(t, excluded, "tmutil: \u001b[31mno");

        var stderr = CapturingStderr(() => SessionRunner.EnsureNuGetCache(host));

        Assert.True(Directory.Exists(host.NuGetCacheDir));
        Assert.True(Directory.Exists(host.NuGetScratchDir));
        Assert.Equal(
            "pen: warning: couldn't exclude ~/.cache/pen from Time Machine backups (tmutil: \\x1b[31mno)\n"
                + $"  hint: run tmutil addexclusion {Shell.Quote(host.CacheRoot)}\n",
            stderr);
    }

    [Fact]
    public void WithNoExclusion_NothingIsExcluded()
    {
        using var t = new TempDir();
        var host = t.Host();
        Assert.Null(host.ExcludeFromBackups);

        var stderr = CapturingStderr(() => SessionRunner.EnsureNuGetCache(host));

        Assert.True(Directory.Exists(host.NuGetScratchDir));
        Assert.Equal("", stderr);
    }

    [Fact]
    public void ALinkedUsersCacheDir_IsUsed_AndLeftAsItIs()
    {
        using var t = new TempDir();
        List<string> excluded = [];
        var host = Recording(t, excluded);
        var target = t.Sub("elsewhere");
        var mode = File.GetUnixFileMode(target);
        Directory.CreateDirectory(host.Home);
        var cache = Path.Combine(host.Home, ".cache");
        File.CreateSymbolicLink(cache, target);

        SessionRunner.EnsureNuGetCache(host);

        Assert.Equal(target, new FileInfo(cache).LinkTarget);
        Assert.Equal(mode, File.GetUnixFileMode(target));
        Assert.True(Directory.Exists(Path.Combine(target, "pen", "nuget", "packages")));
        Assert.True(Directory.Exists(Path.Combine(target, "pen", "nuget", "scratch")));
        Assert.Equal([host.CacheRoot], excluded);
    }

    [Theory]
    [MemberData(nameof(OwnComponents))]
    public void ALinkAtAComponentPenOwns_IsRefused_AndItsTargetLeftAlone(string component)
    {
        using var t = new TempDir();
        List<string> excluded = [];
        var host = Recording(t, excluded);
        var link = Path.Combine(host.Home, component);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var target = t.Sub("elsewhere");
        File.CreateSymbolicLink(link, target);

        var error = Assert.Throws<PenException>(() => SessionRunner.EnsureNuGetCache(host));

        Assert.Equal(
            $"not starting: ~/{component} is a symlink, and pen keeps its shared caches only in real directories: "
                + "remove the link, and the next session creates an empty one",
            error.Message);
        Assert.True(PathChecks.IsLink(link));
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        Assert.Empty(excluded);
    }

    [Theory]
    [MemberData(nameof(OwnComponents))]
    public void ADanglingLinkAtAComponentPenOwns_IsRefused_AndNothingIsCreatedThere(string component)
    {
        using var t = new TempDir();
        var host = t.Host();
        var link = Path.Combine(host.Home, component);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var target = Path.Combine(t.Path, "missing");
        File.CreateSymbolicLink(link, target);

        var error = Assert.Throws<PenException>(() => SessionRunner.EnsureNuGetCache(host));

        Assert.Contains("is a symlink", error.Message, StringComparison.Ordinal);
        Assert.True(PathChecks.IsLink(link));
        Assert.False(Path.Exists(target));
    }

    [Theory]
    [MemberData(nameof(OwnComponents))]
    public void AFileAtAComponentPenOwns_IsRefused_AndLeftAlone(string component)
    {
        using var t = new TempDir();
        var host = t.Host();
        var file = Path.Combine(host.Home, component);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "not a dir");

        var error = Assert.Throws<PenException>(() => SessionRunner.EnsureNuGetCache(host));

        Assert.Equal(
            $"not starting: ~/{component} isn't a directory: move it aside, and the next session creates an empty one",
            error.Message);
        Assert.Equal("not a dir", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(".cache/pen")]
    [InlineData(".cache/pen/mine")]
    [InlineData(".cache")]
    [InlineData(".cache/PEN")]
    [InlineData(".CACHE/pen/x")]
    public void AHostNuGetFolderThatIsInsideEqualOrHoldsTheCache_IsRefused_AndNothingIsCreated(string relative)
    {
        using var t = new TempDir();
        var host = t.Host();
        host = host with { NuGetPackages = Path.Combine(host.Home, relative) };

        var error = Assert.Throws<PenException>(() => SessionRunner.EnsureNuGetCache(host));

        Assert.Contains("NUGET_PACKAGES", error.Message, StringComparison.Ordinal);
        Assert.Contains("point NUGET_PACKAGES at a folder elsewhere", error.Message, StringComparison.Ordinal);
        Assert.False(Path.Exists(host.CacheRoot));
    }

    [Fact]
    public void AHostNuGetFolderThatLinksIntoTheCache_IsRefused()
    {
        using var t = new TempDir();
        var host = t.Host();
        Directory.CreateDirectory(host.CacheRoot);
        var link = Path.Combine(t.Path, "packages-link");
        File.CreateSymbolicLink(link, host.CacheRoot);
        host = host with { NuGetPackages = link };

        Assert.Throws<PenException>(() => SessionRunner.EnsureNuGetCache(host));
    }

    [Fact]
    public void AHostNuGetFolderElsewhere_IsAccepted()
    {
        using var t = new TempDir();
        var host = t.Host();
        host = host with { NuGetPackages = Path.Combine(host.Home, ".nuget", "packages") };

        SessionRunner.EnsureNuGetCache(host);

        Assert.True(Directory.Exists(host.NuGetScratchDir));
    }
}
