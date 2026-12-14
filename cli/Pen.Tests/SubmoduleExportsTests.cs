namespace Pen.Tests;

/// <summary>
/// The submodule checkouts a session's git filter serves, from the main checkout's index at the start, and the
/// directories on the way to them: made where missing, refused where they're anything but directories reached by
/// their own path, and checked again just before the session's mounts are written.
/// </summary>
public class SubmoduleExportsTests
{
    /// <summary>An object ID for gitlinks that point at nothing in particular.</summary>
    private const string Commit = "0123456789abcdef0123456789abcdef01234567";

    private static void AddGitlink(string repo, string path, string commit = Commit) =>
        Git.Run(repo, "update-index", "--add", "--cacheinfo", $"160000,{commit},{path}");

    private static PenException Refused(string repo) =>
        Assert.Throws<PenException>(() => SubmoduleExports.Plan(repo, Path.Combine(repo, ".git")));

    [Fact]
    public void ARepoWithoutSubmodules_OrWithoutAnIndex_ServesNone()
    {
        using var t = new TempDir();
        var empty = t.Sub("empty");
        Git.Run(empty, "init", "-q");
        var repo = Git.Repo(t.Sub("repo"));

        Assert.Same(SubmoduleExports.None, SubmoduleExports.Plan(empty, Path.Combine(empty, ".git")));
        Assert.Same(SubmoduleExports.None, SubmoduleExports.Plan(repo, Path.Combine(repo, ".git")));
    }

    [Fact]
    public void EachSubmoduleInTheIndexIsServed_CheckedOutOrNot_AndTheDirectoriesOnTheWayAreBound()
    {
        using var t = new TempDir();
        var library = Git.Repo(t.Sub("library"));
        var repo = Git.Repo(t.Sub("repo"));
        Git.Run(repo, "-c", "protocol.file.allow=always", "submodule", "add", "-q", library, "sub");
        Git.Run(repo, "-c", "protocol.file.allow=always", "submodule", "add", "-q", library, "libs/deep/foo");
        // A gitlink whose checkout was never made, or was removed.
        AddGitlink(repo, "lib");
        AddGitlink(repo, "libs/bar");

        var plan = SubmoduleExports.Plan(repo, Path.Combine(repo, ".git"));

        Assert.Equal(["lib", "libs/bar", "libs/deep/foo", "sub"], plan.Checkouts.Select(dir => dir.RelativePath));
        Assert.Equal(["libs", "libs/deep"], plan.Parents.Select(dir => dir.RelativePath));
        Assert.All(plan.Checkouts.Concat(plan.Parents), dir =>
        {
            Assert.Equal(Path.Combine(repo, dir.RelativePath), dir.Path);
            Assert.True(Directory.Exists(dir.Path), dir.Path);
            var status = Native.Stat(dir.Path, follow: false)!.Value;
            Assert.Equal((status.Device, status.Inode), (dir.Device, dir.Inode));
        });
        plan.ThrowIfChanged();
    }

    [Fact]
    public void ANestedSubmodule_IsServedByItsSuperprojectsCheckout()
    {
        using var t = new TempDir();
        var inner = Git.Repo(t.Sub("inner"));
        var outer = Git.Repo(t.Sub("outer"));
        Git.Run(outer, "-c", "protocol.file.allow=always", "submodule", "add", "-q", inner, "inner");
        Git.Run(outer, "commit", "-q", "-m", "inner");
        var repo = Git.Repo(t.Sub("repo"));
        Git.Run(repo, "-c", "protocol.file.allow=always", "submodule", "add", "-q", outer, "outer");
        Git.Run(repo, "-c", "protocol.file.allow=always", "submodule", "update", "-q", "--init", "--recursive");
        Assert.True(File.Exists(Path.Combine(repo, "outer", "inner", ".git")));

        var plan = SubmoduleExports.Plan(repo, Path.Combine(repo, ".git"));

        Assert.Equal(["outer"], plan.Checkouts.Select(dir => dir.RelativePath));
        Assert.Empty(plan.Parents);
    }

    [Fact]
    public void ASha256RepositorysIndexIsRead()
    {
        using var t = new TempDir();
        var repo = t.Sub("repo");
        Git.Run(repo, "init", "-q", "--object-format=sha256");
        AddGitlink(repo, "sub", new string('a', 64));

        Assert.Equal(["sub"], SubmoduleExports.Plan(repo, Path.Combine(repo, ".git")).Checkouts
            .Select(dir => dir.RelativePath));
    }

    [Theory]
    [InlineData("sub", "its checkout is a symlink")]
    [InlineData("libs/foo", "libs is a symlink")]
    public void ASymlinkOnTheWayIsRefused(string gitlink, string why)
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        AddGitlink(repo, gitlink);
        var elsewhere = t.Sub("elsewhere", "foo");
        File.CreateSymbolicLink(Path.Combine(repo, gitlink.Split('/')[0]), Path.GetDirectoryName(elsewhere)!);

        var error = Refused(repo);

        Assert.Contains($"the submodule {gitlink} can't be served: {why}", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ACheckoutThatIsntADirectoryIsRefused()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        AddGitlink(repo, "sub");
        File.WriteAllText(Path.Combine(repo, "sub"), "");

        Assert.Contains("the submodule sub can't be served: its checkout isn't a directory", Refused(repo).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ASubmoduleInDotPenIsRefused_BeforeAnythingIsMadeForAnother()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        AddGitlink(repo, ".pen/sub");
        AddGitlink(repo, "zz");

        Assert.Contains("the submodule .pen/sub is in .pen", Refused(repo).Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(repo, ".pen")));
        Assert.False(Directory.Exists(Path.Combine(repo, "zz")));
    }

    [Fact]
    public void ASubmoduleWithAControlCharacterInItsPathIsRefused_BeforeAnythingIsMade()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        AddGitlink(repo, "a\tb");

        Assert.Contains("has a control character in its path", Refused(repo).Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateDirectories(repo, "a*"));
    }

    [Fact]
    public void AnIndexPenCantReadIsRefused()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        File.WriteAllText(Path.Combine(repo, ".git", "index"), "DIRC garbage");

        Assert.Contains("pen can't read the submodules in .git/index", Refused(repo).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ASplitIndex_WhoseEntriesPenCantSee_IsRefused_SayingHowToTurnItOff()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Run(repo, "update-index", "--split-index");

        var error = Refused(repo);

        Assert.Contains("it's a split index", error.Message, StringComparison.Ordinal);
        Assert.Contains("core.splitIndex", error.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public void AnIndexThatsASymlinkIsRefused()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        AddGitlink(repo, "sub");
        var index = Path.Combine(repo, ".git", "index");
        File.Move(index, Path.Combine(t.Path, "index"));
        File.CreateSymbolicLink(index, Path.Combine(t.Path, "index"));

        Assert.Contains(".git/index isn't a regular file", Refused(repo).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MoreSubmodulesThanItServesAreRefused_BeforeAnythingIsMade()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Run(repo, ["update-index", "--add", .. Enumerable.Range(0, SubmoduleExports.MaxCheckouts + 1)
            .SelectMany(i => new[] { "--cacheinfo", $"160000,{Commit},sub{i}" })]);

        Assert.Contains($"pen serves at most {SubmoduleExports.MaxCheckouts}", Refused(repo).Message,
            StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(repo, "sub0")));
    }

    [Fact]
    public void AFileGitsConfigIncludesInACheckout_WhichPenKeepsReadOnly_IsRefused()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        AddGitlink(repo, "sub");
        var plan = SubmoduleExports.Plan(repo, Path.Combine(repo, ".git"));

        plan.RefuseMountsInCheckouts(
            repo, [new(Path.Combine(repo, ".git"), ReadOnly: false), new(Path.Combine(repo, "x"), ReadOnly: true)]);
        var error = Assert.Throws<PenException>(
            () => plan.RefuseMountsInCheckouts(repo, [new(Path.Combine(repo, "sub", "x.inc"), true)]));

        Assert.Contains("git's config includes sub/x.inc, in the submodule sub", error.Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("swap", "is another directory now")]
    [InlineData("symlink", "is a symlink now")]
    [InlineData("remove", "is gone")]
    public void ACheckoutOrADirectoryOnTheWayThatChangedAfterThePlanStopsTheStart(string change, string message)
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        AddGitlink(repo, "libs/foo");
        var plan = SubmoduleExports.Plan(repo, Path.Combine(repo, ".git"));
        var libs = Path.Combine(repo, "libs");

        Directory.Move(libs, Path.Combine(repo, "moved"));
        if (change == "swap")
            Directory.CreateDirectory(Path.Combine(libs, "foo"));
        else if (change == "symlink")
            File.CreateSymbolicLink(libs, Path.Combine(repo, "moved"));

        var error = Assert.Throws<PenException>(plan.ThrowIfChanged);
        Assert.Contains($"libs, which this session serves or binds for a submodule, {message}", error.Message,
            StringComparison.Ordinal);
    }
}
