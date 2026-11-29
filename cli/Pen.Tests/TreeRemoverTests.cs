using System.Globalization;
using System.Net.Sockets;

namespace Pen.Tests;

/// <summary>
/// TreeRemover removes an agent-written tree without following a symlink in it:
/// a link's target survives, a linked directory isn't entered or chmodded,
/// unreadable directories and files go, a file outside reached by a hard link or
/// a symlink keeps its mode, a FIFO is never opened, and a tree too deep to name
/// is reported rather than crashing. A root that would be resolved through a link
/// at it, or that's too broad (near /, a home or an ancestor of one, however the
/// home or the root is spelled), is refused before anything is changed, and so is
/// every root while a home can't be looked up or looked at. So is a root that isn't
/// strictly inside the base the caller names, by its text or its parent's real path.
/// Every root and home here is inside the test's temp dir, and every link points
/// inside it, except literal roots the text checks refuse before anything is read,
/// a link to / under which nothing exists, and checks that only stat /dev or list
/// paths.
/// </summary>
public class TreeRemoverTests
{
    private const UnixFileMode Mode0500 = UnixFileMode.UserRead | UnixFileMode.UserExecute;
    private const UnixFileMode Rwx = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static void Sh(string script, params string[] args)
    {
        var r = Proc.Capture("sh", ["-c", script, "sh", .. args]);
        Assert.True(r.ExitStatus.ExitCode == 0, r.StandardError);
    }

    /// <summary>A home for the removal that's inside the temp dir and holds none of the roots under test.</summary>
    private static string HomeIn(TempDir t) => Path.Combine(t.Path, "home");

    /// <summary>Removes <paramref name="root"/> inside the temp dir, with <see cref="HomeIn"/> as the home.</summary>
    private static IReadOnlyList<TreeRemovalFailure> Remove(TempDir t, string root) =>
        TreeRemover.Remove(root, t.Path, HomeIn(t));

    /// <summary>Fails instead of hanging the suite if removal opens a FIFO.</summary>
    private static IReadOnlyList<TreeRemovalFailure> RemoveWithin10s(TempDir t, string root)
    {
        var task = Task.Factory.StartNew(() => Remove(t, root), TaskCreationOptions.LongRunning);
        Assert.True(task.Wait(TimeSpan.FromSeconds(10)), "blocked: a FIFO was opened");
        return task.Result;
    }

    private static void AssertRemoved(IReadOnlyList<TreeRemovalFailure> failures, string root)
    {
        Assert.Empty(failures);
        Assert.False(PathChecks.ExistsOrIsLink(root));
    }

    [Fact]
    public void ALinkToAnOutsideFile_IsUnlinked_AndItsTargetSurvives()
    {
        using var t = new TempDir();
        var outside = Path.Combine(t.Sub("outside"), "keep");
        File.WriteAllText(outside, "mine");
        var tree = t.Sub("tree", "sub");
        File.CreateSymbolicLink(Path.Combine(tree, "link"), outside);
        var root = Path.Combine(t.Path, "tree");

        AssertRemoved(Remove(t, root), root);
        Assert.Equal("mine", File.ReadAllText(outside));
    }

    [Fact]
    public void ALinkToAnOutsideDirectory_IsNotEntered_SoItsContentsAndModeSurvive()
    {
        using var t = new TempDir();
        var outside = t.Sub("outside");
        File.WriteAllText(Path.Combine(outside, "keep"), "mine");
        var outsideSub = t.Sub("outside", "sub");
        File.WriteAllText(Path.Combine(outsideSub, "keep"), "mine too");
        File.SetUnixFileMode(outsideSub, Mode0500);
        File.SetUnixFileMode(outside, Mode0500);
        try
        {
            var root = t.Sub("tree");
            File.CreateSymbolicLink(Path.Combine(root, "link"), outside);
            File.CreateSymbolicLink(Path.Combine(t.Sub("tree", "a"), "to-sub"), outsideSub);

            AssertRemoved(Remove(t, root), root);
            Assert.Equal(Mode0500, File.GetUnixFileMode(outside));
            Assert.Equal(Mode0500, File.GetUnixFileMode(outsideSub));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(outside, "keep")));
            Assert.Equal("mine too", File.ReadAllText(Path.Combine(outsideSub, "keep")));
        }
        finally
        {
            File.SetUnixFileMode(outside, Rwx);
            File.SetUnixFileMode(outsideSub, Rwx);
        }
    }

    /// <summary>
    /// A hard link and a symlink to an outside file with mode 0000 are unlinked, and the file keeps its mode, its
    /// content and its one remaining name: a file's own mode is never changed.
    /// </summary>
    [Fact]
    public void AHardLinkAndASymlinkToAnOutside0000File_AreUnlinked_AndTheFileIsUnchanged()
    {
        using var t = new TempDir();
        var outside = Path.Combine(t.Sub("outside"), "keep");
        File.WriteAllText(outside, "mine");
        var root = t.Sub("tree");
        var sub = t.Sub("tree", "sub");
        Sh("ln \"$1\" \"$2\"", outside, Path.Combine(root, "hard"));
        File.CreateSymbolicLink(Path.Combine(sub, "soft"), outside);
        File.SetUnixFileMode(outside, UnixFileMode.None);
        try
        {
            AssertRemoved(Remove(t, root), root);
            Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(outside));
            Assert.Equal(1UL, Native.Stat(outside, follow: false)!.Value.Links);
            File.SetUnixFileMode(outside, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Assert.Equal("mine", File.ReadAllText(outside));
        }
        finally
        {
            File.SetUnixFileMode(outside, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void DotFilesAndDotDirectories_AreRemoved()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, ".hidden"), "x");
        var dotDir = t.Sub("tree", ".dir");
        File.WriteAllText(Path.Combine(dotDir, ".inner"), "x");
        File.WriteAllText(Path.Combine(dotDir, "file"), "x");
        File.WriteAllText(Path.Combine(t.Sub("tree", ".dir", ".nested"), "file"), "x");

        AssertRemoved(Remove(t, root), root);
    }

    [Fact]
    public void ADanglingLink_IsUnlinked()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.CreateSymbolicLink(Path.Combine(root, "dangling"), Path.Combine(t.Path, "nowhere"));

        AssertRemoved(Remove(t, root), root);
    }

    [Fact]
    public void A0500DirectoryAnd0000FilesAndDirectories_AreRemoved()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var readOnly = t.Sub("tree", "read-only");
        var locked = t.Sub("tree", "read-only", "locked");
        var file = Path.Combine(readOnly, "file");
        File.WriteAllText(file, "x");
        File.WriteAllText(Path.Combine(locked, "inner"), "x");
        File.SetUnixFileMode(file, UnixFileMode.None);
        File.SetUnixFileMode(locked, UnixFileMode.None);
        File.SetUnixFileMode(readOnly, Mode0500);
        File.SetUnixFileMode(root, Mode0500);

        AssertRemoved(Remove(t, root), root);
    }

    [Fact]
    public void AFifoAndASocket_AreUnlinkedWithoutBeingOpened()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var sub = t.Sub("tree", "sub");
        Sh("mkfifo \"$1\" \"$2\"", Path.Combine(root, "pipe"), Path.Combine(sub, "pipe"));
        using (var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
            socket.Bind(new UnixDomainSocketEndPoint(Path.Combine(sub, "sock")));

        AssertRemoved(RemoveWithin10s(t, root), root);
    }

    [Fact]
    public void DeepNesting_IsRemoved_LinksAtTheBottomIncluded()
    {
        using var t = new TempDir();
        var outside = Path.Combine(t.Sub("outside"), "keep");
        File.WriteAllText(outside, "mine");
        var root = t.Sub("tree");
        // 300 levels: deep enough for recursion to matter, short enough for macOS's 1024-byte PATH_MAX.
        var bottom = Path.Combine([root, .. Enumerable.Repeat("d", 300)]);
        Assert.True(bottom.Length < 1000, $"{bottom.Length} characters");
        Directory.CreateDirectory(bottom);
        File.WriteAllText(Path.Combine(bottom, "file"), "x");
        File.CreateSymbolicLink(Path.Combine(bottom, "link"), outside);
        File.SetUnixFileMode(bottom, Mode0500);

        AssertRemoved(Remove(t, root), root);
        Assert.Equal("mine", File.ReadAllText(outside));
    }

    [Fact]
    public void ATreeTooDeepToName_IsReported_WithOnlyItsCause()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "file"), "x");
        // 30 levels of a 200-character name is past PATH_MAX on macOS (1024) and Linux (4096). It's built from the
        // bottom up by moves between short paths, since no path call can name its deep end.
        var name = new string('d', 200);
        var chain = t.Sub("chain");
        var wrapper = Path.Combine(t.Path, "wrapper");
        for (var i = 0; i < 30; i++)
        {
            Directory.CreateDirectory(wrapper);
            Directory.Move(chain, Path.Combine(wrapper, name));
            Directory.Move(wrapper, chain);
        }
        Directory.Move(chain, Path.Combine(root, name));
        try
        {
            var failures = Remove(t, root);

            // The one failure is the first directory whose path is too long to name (lstat refuses a path of
            // PATH_MAX characters or more), not a directory above it that couldn't be removed because that one is
            // still there. That would carry the parent's path, and a "not empty" error that isn't "gone".
            var pathMax = OperatingSystem.IsMacOS() ? 1024 : 4096;
            var tooLong = Path.Combine(root, name);
            while (tooLong.Length < pathMax)
                tooLong += "/" + name;
            var failure = Assert.Single(failures);
            Assert.Equal(tooLong, failure.Path);
            Assert.IsType<IOException>(failure.Error);
            Assert.IsNotType<DirectoryNotFoundException>(failure.Error);
            Assert.True(Directory.Exists(root));
            Assert.False(File.Exists(Path.Combine(root, "file")));
        }
        finally
        {
            Sh("rm -rf \"$1\"", root);
        }
    }

    [Fact]
    public void ARootThatIsALinkToADirectory_IsUnlinked_NotEntered()
    {
        using var t = new TempDir();
        var outside = t.Sub("outside");
        File.WriteAllText(Path.Combine(outside, "keep"), "mine");
        File.SetUnixFileMode(outside, Mode0500);
        try
        {
            var root = Path.Combine(t.Path, "tree");
            File.CreateSymbolicLink(root, outside);

            AssertRemoved(Remove(t, root), root);
            Assert.Equal(Mode0500, File.GetUnixFileMode(outside));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(outside, "keep")));
        }
        finally
        {
            File.SetUnixFileMode(outside, Rwx);
        }
    }

    /// <summary>
    /// With a trailing slash the root would be resolved through a link there, and the link's target emptied and
    /// removed, so it's refused and the link and its target are left as they were.
    /// </summary>
    [Theory]
    [InlineData("/")]
    [InlineData("//")]
    public void ALinkRootWithATrailingSlash_IsRefused_AndTheLinkAndItsTargetSurvive(string slashes)
    {
        using var t = new TempDir();
        var outside = t.Sub("outside");
        File.WriteAllText(Path.Combine(outside, "keep"), "mine");
        File.SetUnixFileMode(outside, Mode0500);
        try
        {
            var root = Path.Combine(t.Path, "tree");
            File.CreateSymbolicLink(root, outside);

            var error = Assert.Throws<ArgumentException>(() => Remove(t, root + slashes));
            Assert.Equal("root", error.ParamName);
            Assert.True(PathChecks.IsLink(root));
            Assert.Equal(Mode0500, File.GetUnixFileMode(outside));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(outside, "keep")));
        }
        finally
        {
            File.SetUnixFileMode(outside, Rwx);
        }
    }

    /// <summary>
    /// A root that ends in /. or in a real directory of the link's target followed by /.. resolves through the link,
    /// so it's refused and the link and its target are left as they were.
    /// </summary>
    [Theory]
    [InlineData("/.")]
    [InlineData("/keep/..")]
    public void ALinkRootWithADotComponent_IsRefused_AndTheLinkAndItsTargetSurvive(string suffix)
    {
        using var t = new TempDir();
        var outside = t.Sub("outside");
        var keep = t.Sub("outside", "keep");
        File.WriteAllText(Path.Combine(keep, "file"), "mine");
        File.SetUnixFileMode(outside, Mode0500);
        try
        {
            var root = Path.Combine(t.Path, "tree");
            File.CreateSymbolicLink(root, outside);

            var error = Assert.Throws<ArgumentException>(() => Remove(t, root + suffix));
            Assert.Equal("root", error.ParamName);
            Assert.True(PathChecks.IsLink(root));
            Assert.Equal(Mode0500, File.GetUnixFileMode(outside));
            Assert.Equal("mine", File.ReadAllText(Path.Combine(keep, "file")));
        }
        finally
        {
            File.SetUnixFileMode(outside, Rwx);
        }
    }

    /// <summary>A root whose parent can't be searched is the one failure, and nothing changes.</summary>
    [Fact]
    public void ARootWhoseParentCantBeSearched_IsTheOneFailure_AndNothingChanges()
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root can search a 0000 directory");
        using var t = new TempDir();
        var parent = t.Sub("parent");
        var root = t.Sub("parent", "tree");
        File.WriteAllText(Path.Combine(root, "keep"), "mine");
        File.SetUnixFileMode(parent, UnixFileMode.None);
        try
        {
            var failure = Assert.Single(Remove(t, root));
            Assert.Equal(root, failure.Path);
        }
        finally
        {
            File.SetUnixFileMode(parent, Rwx);
        }
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "keep")));
    }

    /// <summary>
    /// The root guard refuses a root that is or holds a home by identity, so a home inside the tree can't be reached
    /// by a path that passes it without a bind mount. The walk's own check is tested through the seam that takes the
    /// guarded identities: the guarded directory and its parents stay, and the failure names it.
    /// </summary>
    [Fact]
    public void AGuardedDirectoryInsideTheTree_IsNotEntered_AndItsParentsStay()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        var middle = t.Sub("tree", "middle");
        var guardedDir = t.Sub("tree", "middle", "guarded");
        File.WriteAllText(Path.Combine(guardedDir, "keep"), "mine");
        File.WriteAllText(Path.Combine(root, "gone"), "x");
        var status = Native.Stat(guardedDir, follow: false)!.Value;
        var rootStatus = Native.Stat(root, follow: false)!.Value;

        HashSet<(ulong Device, ulong Inode)> guarded = [(status.Device, status.Inode)];
        var failure = Assert.Single(TreeRemover.RemoveWalkForTest(root, guarded, rootStatus.Device));

        Assert.Equal(guardedDir, failure.Path);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(guardedDir, "keep")));
        Assert.True(Directory.Exists(middle));
        Assert.True(Directory.Exists(root));
        Assert.False(File.Exists(Path.Combine(root, "gone")));
    }

    /// <summary>
    /// A directory on another device from the root's isn't entered. No mount is available, so the seam is given a
    /// device that isn't the tree's: the root is refused and nothing is changed.
    /// </summary>
    [Fact]
    public void ADirectoryOnAnotherDeviceFromTheRoot_IsNotEntered()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "keep"), "mine");
        var rootStatus = Native.Stat(root, follow: false)!.Value;

        HashSet<(ulong Device, ulong Inode)> guarded = [];
        var failure = Assert.Single(TreeRemover.RemoveWalkForTest(root, guarded, rootStatus.Device + 1));

        Assert.Equal(root, failure.Path);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "keep")));
    }

    [Theory]
    [InlineData("/")]
    [InlineData("//")]
    public void ADirectoryRootWithATrailingSlash_IsRefused_AndLeftAlone(string slashes)
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "keep"), "mine");

        var error = Assert.Throws<ArgumentException>(() => Remove(t, root + slashes));
        Assert.Equal("root", error.ParamName);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "keep")));
    }

    [Fact]
    public void ARootThatIsAFile_IsUnlinked()
    {
        using var t = new TempDir();
        var root = Path.Combine(t.Path, "tree");
        File.WriteAllText(root, "x");

        AssertRemoved(Remove(t, root), root);
    }

    /// <summary>
    /// A root with nothing there, under a dangling link or under a file, is nothing to remove, whatever the homes,
    /// missing or not; only one whose text holds a home is refused.
    /// </summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("dangling/missing")]
    [InlineData("file/missing")]
    public void AMissingRoot_IsNothingToRemove(string relativeRoot)
    {
        using var t = new TempDir();
        File.CreateSymbolicLink(Path.Combine(t.Path, "dangling"), Path.Combine(t.Path, "nowhere"));
        File.WriteAllText(Path.Combine(t.Path, "file"), "x");
        var home = t.Sub("users", "me");
        var root = Path.Combine(t.Path, relativeRoot);

        Assert.Empty(Remove(t, root));
        Assert.Empty(TreeRemover.Remove(root, t.Path, home));
        Assert.Empty(TreeRemover.RemoveForTest(root, t.Path, home, new AccountHomeLookup.None()));
        Assert.Empty(TreeRemover.RemoveForTest(
            root, t.Path, HomeIn(t), new AccountHomeLookup.Found(Path.Combine(t.Path, "missing-account-home"))));
        var error = Assert.Throws<ArgumentException>(
            () => TreeRemover.Remove(root, t.Path, Path.Combine(root, "me")));
        Assert.Equal("root", error.ParamName);
        Assert.True(Directory.Exists(home));
        Assert.True(PathChecks.IsLink(Path.Combine(t.Path, "dangling")));
        Assert.Equal("x", File.ReadAllText(Path.Combine(t.Path, "file")));
    }

    /// <summary>
    /// Each of these is refused by its text alone, which is checked before anything is read or changed, so none of
    /// them is ever looked at; the home is never reached either. The root's own checks come before the containment
    /// check, and are what refuse them.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("relative/tree")]
    [InlineData("/")]
    [InlineData("//")]
    [InlineData("/tmp/link/..")]
    [InlineData("/tmp/./tree")]
    [InlineData("/tmp//tree")]
    [InlineData("/tmp/tree/")]
    [InlineData("/tmp/tree//")]
    [InlineData("/Users")]
    [InlineData("/Users/name")]
    [InlineData("/home/name")]
    [InlineData("/private/tmp")]
    [InlineData("/var/folders")]
    [InlineData("/tmp/x")]
    public void ARelativeUnnormalizedSlashEndedOrTooShortRoot_IsRefused(string root)
    {
        var error = Assert.Throws<ArgumentException>(
            () => TreeRemover.Remove(root, "/nonexistent/pen-test", "/nonexistent/pen-test/home"));
        Assert.Equal("root", error.ParamName);
        Assert.DoesNotContain("isn't inside", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ARelativeHome_IsRefused()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "keep"), "mine");

        var error = Assert.Throws<ArgumentException>(() => TreeRemover.Remove(root, t.Path, "relative/home"));
        Assert.Equal("home", error.ParamName);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "keep")));
    }

    /// <summary>
    /// The home, the home given with a trailing slash or a .., the home in another case (which macOS folds),
    /// and the home's ancestors are all refused, and the home is left as it was. The base is the temp dir's parent,
    /// so the temp dir itself is inside it and the home guard is what refuses each one.
    /// </summary>
    [Theory]
    [InlineData("users/me", "")]
    [InlineData("users/me", "/")]
    [InlineData("users/me", "//")]
    [InlineData("users/me", "/../me")]
    [InlineData("users/ME", "")]
    [InlineData("users", "")]
    [InlineData("USERS", "")]
    [InlineData("", "")]
    public void TheHomeOrAnAncestorOfIt_IsRefused(string relativeRoot, string homeSuffix)
    {
        using var t = new TempDir();
        var home = t.Sub("users", "me");
        File.WriteAllText(Path.Combine(home, "keep"), "mine");
        var root = relativeRoot.Length == 0 ? t.Path : Path.Combine(t.Path, relativeRoot);

        var error = Assert.Throws<ArgumentException>(
            () => TreeRemover.Remove(root, Path.GetDirectoryName(t.Path)!, home + homeSuffix));
        Assert.Equal("root", error.ParamName);
        Assert.DoesNotContain("isn't inside", error.Message, StringComparison.Ordinal);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(home, "keep")));
    }

    [Fact]
    public void AnAncestorOfTheHomeReachedThroughALinkedParent_IsRefused()
    {
        using var t = new TempDir();
        var home = t.Sub("host", "users", "me");
        File.WriteAllText(Path.Combine(home, "keep"), "mine");
        var via = Path.Combine(t.Path, "via");
        File.CreateSymbolicLink(via, Path.Combine(t.Path, "host"));

        var error = Assert.Throws<ArgumentException>(
            () => TreeRemover.Remove(Path.Combine(via, "users"), t.Path, home));
        Assert.Equal("root", error.ParamName);
        Assert.True(PathChecks.IsLink(via));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(home, "keep")));
    }

    [Fact]
    public void TheRealHomeGivenThroughALink_IsRefused()
    {
        using var t = new TempDir();
        var home = t.Sub("users", "me");
        File.WriteAllText(Path.Combine(home, "keep"), "mine");
        var homeLink = Path.Combine(t.Path, "home-link");
        File.CreateSymbolicLink(homeLink, home);

        var error = Assert.Throws<ArgumentException>(() => TreeRemover.Remove(home, t.Path, homeLink));
        Assert.Equal("root", error.ParamName);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(home, "keep")));
    }

    /// <summary>
    /// A home given with .. after a symlink is where the system resolves it, not where its text points: with l a
    /// link to host/users/sub, l/../me is host/users/me. That home and its ancestors are refused, and survive.
    /// </summary>
    [Theory]
    [InlineData("host/users/me")]
    [InlineData("host/users")]
    [InlineData("host")]
    public void AHomeGivenWithDotDotAfterALink_IsGuardedWhereItResolves(string relativeRoot)
    {
        using var t = new TempDir();
        var home = t.Sub("host", "users", "me");
        File.WriteAllText(Path.Combine(home, "keep"), "mine");
        var link = Path.Combine(t.Path, "l");
        File.CreateSymbolicLink(link, t.Sub("host", "users", "sub"));
        var givenHome = link + "/../me";

        var error = Assert.Throws<ArgumentException>(
            () => TreeRemover.Remove(Path.Combine(t.Path, relativeRoot), t.Path, givenHome));
        Assert.Equal("root", error.ParamName);
        Assert.True(PathChecks.IsLink(link));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(home, "keep")));
    }

    /// <summary>
    /// The real ancestors of a home given through a link share no text with it, and are refused by identity.
    /// </summary>
    [Theory]
    [InlineData("host/users")]
    [InlineData("host")]
    public void AnAncestorOfAHomeGivenThroughALink_IsRefused(string relativeRoot)
    {
        using var t = new TempDir();
        var home = t.Sub("host", "users", "me");
        File.WriteAllText(Path.Combine(home, "keep"), "mine");
        var homeLink = Path.Combine(t.Path, "home-link");
        File.CreateSymbolicLink(homeLink, home);

        var error = Assert.Throws<ArgumentException>(
            () => TreeRemover.Remove(Path.Combine(t.Path, relativeRoot), t.Path, homeLink));
        Assert.Equal("root", error.ParamName);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(home, "keep")));
    }

    /// <summary>A root that's a link to the home is the link itself: it's unlinked, the home not entered.</summary>
    [Fact]
    public void ARootThatIsALinkToTheHome_IsUnlinked_AndTheHomeSurvives()
    {
        using var t = new TempDir();
        var home = t.Sub("users", "me");
        File.WriteAllText(Path.Combine(home, "keep"), "mine");
        var root = Path.Combine(t.Path, "to-home");
        File.CreateSymbolicLink(root, home);

        AssertRemoved(TreeRemover.Remove(root, t.Path, home), root);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(home, "keep")));
    }

    /// <summary>
    /// The user database's home is guarded like the home given, by text and by identity, so a fake HOME doesn't
    /// leave the account's home exposed. The account home here is the test's own.
    /// </summary>
    [Theory]
    [InlineData("users/me", "users/me")]
    [InlineData("users", "users/me")]
    [InlineData("host/users/me", "via/users/me")]
    [InlineData("host/users", "via/users/me")]
    public void TheAccountHomeOrAnAncestorOfIt_IsRefused(string relativeRoot, string relativeAccountHome)
    {
        using var t = new TempDir();
        var accountHome = t.Sub("users", "me");
        File.WriteAllText(Path.Combine(accountHome, "keep"), "mine");
        var realHome = t.Sub("host", "users", "me");
        File.WriteAllText(Path.Combine(realHome, "keep"), "mine");
        File.CreateSymbolicLink(Path.Combine(t.Path, "via"), Path.Combine(t.Path, "host"));

        var error = Assert.Throws<ArgumentException>(() => TreeRemover.RemoveForTest(
            Path.Combine(t.Path, relativeRoot), t.Path, HomeIn(t),
            new AccountHomeLookup.Found(Path.Combine(t.Path, relativeAccountHome))));
        Assert.Equal("root", error.ParamName);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(accountHome, "keep")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(realHome, "keep")));
    }

    /// <summary>
    /// A failed user database lookup leaves the account's home unknown, so nothing is removed: the root is the one
    /// failure, with the lookup's problem.
    /// </summary>
    [Fact]
    public void AFailedAccountHomeLookup_RemovesNothing()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "keep"), "mine");

        var failures = TreeRemover.RemoveForTest(root, t.Path, HomeIn(t), new AccountHomeLookup.Failed("lookup broke"));

        var failure = Assert.Single(failures);
        Assert.Equal(root, failure.Path);
        Assert.IsType<IOException>(failure.Error);
        Assert.Contains("lookup broke", failure.Error.Message, StringComparison.Ordinal);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "keep")));
    }

    [Fact]
    public void NoAccountHome_LeavesOnlyTheHomeGivenToGuard()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "file"), "x");

        AssertRemoved(TreeRemover.RemoveForTest(root, t.Path, HomeIn(t), new AccountHomeLookup.None()), root);
    }

    /// <summary>The public overload guards what the user database's lookup finds, alongside the home given.</summary>
    [Fact]
    public void ThePublicOverload_GuardsTheUserDatabasesHome()
    {
        const string home = "/nonexistent/pen-test/home";

        var guarded = TreeRemover.GuardHomes(home);

        switch (Native.GetAccountHome())
        {
            case AccountHomeLookup.Found { Home: var accountHome }:
                Assert.Equal(new[] { home, accountHome }, guarded.Homes);
                Assert.Null(guarded.LookupFailure);
                break;
            case AccountHomeLookup.Failed { Problem: var problem }:
                Assert.Equal(new[] { home }, guarded.Homes);
                Assert.Equal(problem, guarded.LookupFailure);
                break;
            default:
                Assert.Equal(new[] { home }, guarded.Homes);
                Assert.Null(guarded.LookupFailure);
                break;
        }
    }

    /// <summary>
    /// A home in a 0000 directory can't be stat'ed although it may be there, so the guard can't be checked and
    /// nothing is removed: the root is the one failure. That holds for the home given and the account's.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AHomeThatCantBeLookedAt_RemovesNothing(bool asAccountHome)
    {
        Assert.SkipWhen(Native.GetUid() == 0, "root can look inside a 0000 directory");
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "keep"), "mine");
        var locked = t.Sub("locked");
        var home = t.Sub("locked", "me");
        File.SetUnixFileMode(locked, UnixFileMode.None);
        try
        {
            var failures = asAccountHome
                ? TreeRemover.RemoveForTest(root, t.Path, HomeIn(t), new AccountHomeLookup.Found(home))
                : TreeRemover.RemoveForTest(root, t.Path, home, new AccountHomeLookup.None());

            var failure = Assert.Single(failures);
            Assert.Equal(root, failure.Path);
            Assert.IsType<IOException>(failure.Error);
        }
        finally
        {
            File.SetUnixFileMode(locked, Rwx);
        }
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "keep")));
    }

    /// <summary>
    /// A root whose text has enough components but whose parent resolves to / is too near / and is refused. Nothing
    /// exists at the root, so nothing would be touched even if it weren't. The base is the link itself, so the
    /// containment check passes and the breadth guard is what refuses it.
    /// </summary>
    [Fact]
    public void ARootWhoseParentResolvesToSlash_IsRefused()
    {
        using var t = new TempDir();
        var toSlash = Path.Combine(t.Path, "to-slash");
        File.CreateSymbolicLink(toSlash, "/");
        try
        {
            var root = Path.Combine(toSlash, "pen-nonexistent-" + Guid.NewGuid().ToString("N"));

            var error = Assert.Throws<ArgumentException>(() => TreeRemover.Remove(root, toSlash, HomeIn(t)));
            Assert.Equal("root", error.ParamName);
            Assert.Contains("too near /", error.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(toSlash);
        }
    }

    /// <summary>
    /// The paths that guard a home are the home, its real path and each real ancestor; on macOS also the same
    /// directories on the data volume up to its root, which a firmlink hides from realpath, unless the real path is
    /// already there. Pure: nothing is read.
    /// </summary>
    [Theory]
    [InlineData("/Users/me", "/Users/me", false, "/Users/me|/Users/me|/Users|/")]
    [InlineData("/Users/me", "/Users/me", true,
        "/Users/me|/Users/me|/Users|/|/System/Volumes/Data/Users/me|/System/Volumes/Data/Users|/System/Volumes/Data")]
    [InlineData("/tmp/h", "/private/tmp/h", true,
        "/tmp/h|/private/tmp/h|/private/tmp|/private|/"
        + "|/System/Volumes/Data/private/tmp/h|/System/Volumes/Data/private/tmp|/System/Volumes/Data/private"
        + "|/System/Volumes/Data")]
    [InlineData("/System/Volumes/Data/Users/me", "/System/Volumes/Data/Users/me", true,
        "/System/Volumes/Data/Users/me|/System/Volumes/Data/Users/me|/System/Volumes/Data/Users"
        + "|/System/Volumes/Data|/System/Volumes|/System|/")]
    [InlineData("/system/volumes/data/Users/me", "/system/volumes/data/Users/me", true,
        "/system/volumes/data/Users/me|/system/volumes/data/Users/me|/system/volumes/data/Users"
        + "|/system/volumes/data|/system/volumes|/system|/")]
    [InlineData("/", "/", true, "/|/|/System/Volumes/Data")]
    [InlineData("/nonexistent/home", "/nonexistent/home", true,
        "/nonexistent/home|/nonexistent/home|/nonexistent|/"
        + "|/System/Volumes/Data/nonexistent/home|/System/Volumes/Data/nonexistent|/System/Volumes/Data")]
    public void TheGuardedPaths_AreTheHomesRealAncestors_AndOnMacOSTheirDataVolumePaths(
        string home, string realHome, bool macOS, string expected)
    {
        Assert.Equal(expected.Split('|'), TreeRemover.ListGuardedPaths(home, realHome, macOS));
    }

    /// <summary>
    /// A directory on another device from its parent is where a file system is mounted, and is refused. /dev is one
    /// on macOS and Linux; this only stats it.
    /// </summary>
    [Fact]
    public void ARootOnAnotherDeviceFromItsParent_IsRefused()
    {
        var dev = Native.Stat("/dev", follow: false);
        var slash = Native.Stat("/", follow: true);
        Assert.SkipWhen(dev is not { IsDirectory: true } || slash is null || dev.Value.Device == slash.Value.Device,
            "/dev isn't a directory where a file system is mounted here");

        var error = Assert.Throws<ArgumentException>(() => TreeRemover.RefuseMountPoint("/dev", dev!.Value));
        Assert.Equal("root", error.ParamName);
    }

    [Fact]
    public void ARootOnItsParentsDevice_PassesTheMountCheck()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");

        Assert.Null(TreeRemover.RefuseMountPoint(root, Native.Stat(root, follow: false)!.Value));
    }

    [Fact]
    public void ARelativeAccountHome_IsIgnored()
    {
        using var t = new TempDir();
        var root = t.Sub("tree");
        File.WriteAllText(Path.Combine(root, "file"), "x");

        AssertRemoved(
            TreeRemover.RemoveForTest(root, t.Path, HomeIn(t), new AccountHomeLookup.Found("tree")), root);
    }

    [Fact]
    public void ARootBelowTheHome_IsRemoved_AndTheHomeSurvives()
    {
        using var t = new TempDir();
        var home = t.Sub("users", "me");
        File.WriteAllText(Path.Combine(home, "keep"), "mine");
        var root = t.Sub("users", "me", ".local", "state", "pen", "key", "home");
        File.WriteAllText(Path.Combine(root, "file"), "x");

        AssertRemoved(TreeRemover.Remove(root, t.Path, home), root);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(home, "keep")));
    }

    /// <summary>
    /// A root outside the base, the base itself, and a sibling whose name starts with the base's are each refused
    /// by their text, before anything is read, and left as they were.
    /// </summary>
    [Theory]
    [InlineData("other")]
    [InlineData("state")]
    [InlineData("state-x")]
    [InlineData("state-x/tree")]
    public void ARootNotStrictlyInsideTheBase_IsRefused_AndLeftAlone(string relativeRoot)
    {
        using var t = new TempDir();
        var within = t.Sub("state");
        var root = t.Sub(relativeRoot);
        File.WriteAllText(Path.Combine(root, "keep"), "mine");

        var error = Assert.Throws<ArgumentException>(() => TreeRemover.Remove(root, within, HomeIn(t)));

        Assert.Equal("root", error.ParamName);
        Assert.Contains("isn't inside", error.Message, StringComparison.Ordinal);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "keep")));
    }

    /// <summary>
    /// A root whose text is inside the base but whose parent is a link leading out of it resolves outside, so it's
    /// refused: the link and what's behind it are left as they were.
    /// </summary>
    [Theory]
    [InlineData("tree")]
    [InlineData("missing")]
    public void ARootReachedThroughALinkLeadingOutOfTheBase_IsRefused(string name)
    {
        using var t = new TempDir();
        var within = t.Sub("state");
        var outside = t.Sub("outside");
        File.WriteAllText(Path.Combine(t.Sub("outside", "tree"), "keep"), "mine");
        var via = Path.Combine(within, "via");
        File.CreateSymbolicLink(via, outside);

        var error = Assert.Throws<ArgumentException>(
            () => TreeRemover.Remove(Path.Combine(via, name), within, HomeIn(t)));

        Assert.Equal("root", error.ParamName);
        Assert.Contains("isn't inside", error.Message, StringComparison.Ordinal);
        Assert.True(PathChecks.IsLink(via));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(outside, "tree", "keep")));
    }

    /// <summary>A link to a sibling whose name starts with the base's isn't inside the base.</summary>
    [Fact]
    public void ARootReachedThroughALinkToASiblingSharingTheBasesPrefix_IsRefused()
    {
        using var t = new TempDir();
        var within = t.Sub("state");
        var sibling = t.Sub("state-x");
        File.WriteAllText(Path.Combine(t.Sub("state-x", "tree"), "keep"), "mine");
        var via = Path.Combine(within, "via");
        File.CreateSymbolicLink(via, sibling);

        var error = Assert.Throws<ArgumentException>(
            () => TreeRemover.Remove(Path.Combine(via, "tree"), within, HomeIn(t)));

        Assert.Contains("isn't inside", error.Message, StringComparison.Ordinal);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(sibling, "tree", "keep")));
    }

    /// <summary>A link inside the base that leads elsewhere inside it is followed in the parent, and allowed.</summary>
    [Fact]
    public void ARootReachedThroughALinkLeadingElsewhereInTheBase_IsRemoved()
    {
        using var t = new TempDir();
        var within = t.Sub("state");
        var target = t.Sub("state", "real");
        File.WriteAllText(Path.Combine(t.Sub("state", "real", "tree"), "file"), "x");
        var via = Path.Combine(within, "via");
        File.CreateSymbolicLink(via, target);

        AssertRemoved(TreeRemover.Remove(Path.Combine(via, "tree"), within, HomeIn(t)), Path.Combine(target, "tree"));
        Assert.True(PathChecks.IsLink(via));
    }

    /// <summary>
    /// A base given through a link is allowed when the root's text starts with it, since the real paths nest. The
    /// same root given by its real path doesn't start with the base's text, and is refused.
    /// </summary>
    [Fact]
    public void ABaseGivenThroughALink_IsAllowed_WhenTheRealPathsNest()
    {
        using var t = new TempDir();
        var realState = t.Sub("real-state");
        File.WriteAllText(Path.Combine(t.Sub("real-state", "tree"), "file"), "x");
        File.WriteAllText(Path.Combine(t.Sub("real-state", "kept"), "file"), "x");
        var within = Path.Combine(t.Path, "state");
        File.CreateSymbolicLink(within, realState);

        AssertRemoved(TreeRemover.Remove(Path.Combine(within, "tree"), within, HomeIn(t)),
            Path.Combine(realState, "tree"));
        var error = Assert.Throws<ArgumentException>(
            () => TreeRemover.Remove(Path.Combine(realState, "kept"), within, HomeIn(t)));
        Assert.Equal("root", error.ParamName);
        Assert.True(PathChecks.IsLink(within));
        Assert.True(File.Exists(Path.Combine(realState, "kept", "file")));
    }

    /// <summary>A refusal's reason reads as its message did, without the parameter's name .NET appends.</summary>
    [Fact]
    public void ARefusalsReason_LeavesOutTheParameter()
    {
        using var t = new TempDir();
        var within = t.Sub("state");
        var root = t.Sub("other");

        var error = Assert.Throws<ArgumentException>(() => TreeRemover.Remove(root, within, HomeIn(t)));

        Assert.Equal($"pen never removes {root}: it isn't inside {within}", TreeRemover.DescribeRefusal(error));
        Assert.Equal("no parameter", TreeRemover.DescribeRefusal(new ArgumentException("no parameter")));
    }

    /// <summary>A base that isn't a normalized absolute path without a trailing slash, / too, is refused.</summary>
    [Theory]
    [InlineData("relative/state")]
    [InlineData("{0}/state/")]
    [InlineData("{0}/./state")]
    [InlineData("{0}/state/sub/..")]
    [InlineData("{0}//state")]
    [InlineData("/")]
    [InlineData("")]
    public void AnUnnormalizedBase_IsRefused(string withinFormat)
    {
        using var t = new TempDir();
        var root = t.Sub("state", "tree");
        File.WriteAllText(Path.Combine(root, "keep"), "mine");

        var error = Assert.Throws<ArgumentException>(
            () => TreeRemover.Remove(root, string.Format(CultureInfo.InvariantCulture, withinFormat, t.Path),
                HomeIn(t)));

        Assert.Equal("within", error.ParamName);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(root, "keep")));
    }

    /// <summary>
    /// A name that isn't valid UTF-8 reaches .NET decoded, with U+FFFD, and a decoy
    /// can hold that decoded name. The decoy is typed by its own path, so a link there
    /// is unlinked and not entered, and the badly named directory stays, reported.
    /// Needs a file system that takes the name; skips on one that doesn't (APFS).
    /// </summary>
    [Fact]
    public void ADecoyWithABadNamesDecodedName_IsTypedByItsOwnPath()
    {
        using var t = new TempDir();
        var outside = t.Sub("outside");
        File.WriteAllText(Path.Combine(outside, "keep"), "mine");
        var root = t.Sub("tree");
        var r = Proc.Capture("sh", ["-c", "cd \"$1\" && mkdir \"$(printf 'bad\\377')\"", "sh", root]);
        var refused = r.ExitStatus.ExitCode != 0
            && r.StandardError.Contains("llegal byte sequence", StringComparison.Ordinal);
        Assert.SkipWhen(refused, "the file system refuses names that aren't valid UTF-8");
        Assert.True(r.ExitStatus.ExitCode == 0, r.StandardError);
        Sh("cd \"$1\" && ln -s \"$2\" \"$(printf 'bad\\357\\277\\275')\"", root, outside);
        try
        {
            var failures = Remove(t, root);

            var failure = Assert.Single(failures);
            Assert.Equal(root, failure.Path);
            Assert.Equal("mine", File.ReadAllText(Path.Combine(outside, "keep")));
            Assert.False(PathChecks.IsLink(Path.Combine(root, "bad\uFFFD")));
        }
        finally
        {
            Sh("rm -rf \"$1\"", root);
        }
    }
}
