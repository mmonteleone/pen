using System.Text;
using Pen.Proxy.Watching;

namespace Pen.Proxy.Tests;

public class TreeRulesTests
{
    private const string Tree = "/work/project";

    private static readonly TreeRules Rules = new(Tree, $"{Tree}/.git", ["vendor/lib/.git"]);

    private static TreeNotice Entry(string path) => new(TreeNoticeKind.Entry, TreePaths.FromText(path), 0);

    private static TreeNotice DotGit(string path) => new(TreeNoticeKind.DotGit, TreePaths.FromText(path), 0);

    /// <summary>Decides what a change a notifier reports by its full path asks, as the watcher does.</summary>
    private static TreeNotice? NoticeFor(TreeRules rules, string fullPath, bool contentChanged) =>
        rules.RelativePath(fullPath) is { } relative ? rules.NoticeFor(relative, contentChanged, queued: 0) : null;

    // What a change asks

    [Theory]
    [InlineData("src", "src")]
    [InlineData("src/a/b", "src/a/b")]
    [InlineData("src/a/", "src/a")]
    [InlineData(".github/workflows", ".github/workflows")]
    [InlineData(".gitignore", ".gitignore")]
    [InlineData("x.git", "x.git")]
    public void ANewEntryWithNoDotGitOnItsPathMayBeADirectoryToScan(string relative, string expected) =>
        Assert.Equal(Entry(expected), NoticeFor(Rules, $"{Tree}/{relative}", false));

    [Theory]
    [InlineData("src/a/.git", "src/a/.git")]
    [InlineData("src/a/.GIT", "src/a/.GIT")]
    [InlineData("src/a/.Git", "src/a/.Git")]
    [InlineData("src/a/git~1", "src/a/git~1")]
    [InlineData("src/a/.git.", "src/a/.git.")]
    [InlineData("src/a/.g\u200Cit", "src/a/.g\u200Cit")]
    [InlineData(".GIT", ".GIT")]
    [InlineData("src/a/.git/objects/ab", "src/a/.git")]
    [InlineData("src/a/.git/config", "src/a/.git")]
    [InlineData("src/.Git/b/.git", "src/.Git")]
    public void TheFirstDotGitOnThePathIsTheOneToCheck(string relative, string expected)
    {
        Assert.Equal(DotGit(expected), NoticeFor(Rules, $"{Tree}/{relative}", false));
        Assert.Equal(DotGit(expected), NoticeFor(Rules, $"{Tree}/{relative}", true));
    }

    [Theory]
    [InlineData("/work/other/.git")]
    [InlineData("/work/project-2/.git")]
    [InlineData("/work/project")]
    [InlineData("/work/project/")]
    [InlineData("/work/project/.git")]
    [InlineData("/work/project/.git/objects/ab/cdef")]
    [InlineData("/work/project/.git/modules/sub/.git")]
    [InlineData("/work/project/vendor/lib/.git/HEAD")]
    [InlineData("/work/project/src/../.git")]
    [InlineData("/work/project/src/./a")]
    [InlineData("/work/project//src")]
    public void LeavesWhatsOutsideTheTree_TheGitDir_KeptEntries_AndOddPaths(string fullPath)
    {
        Assert.Null(NoticeFor(Rules, fullPath, false));
        Assert.Null(NoticeFor(Rules, fullPath, true));
    }

    [Fact]
    public void AFilesContentChangingMattersOnlyForADotGit()
    {
        Assert.Null(NoticeFor(Rules, $"{Tree}/src/main.c", true));
        Assert.Equal(DotGit("src/.git"), NoticeFor(Rules, $"{Tree}/src/.git", true));
    }

    [Fact]
    public void AKeptEntryItselfIsLookedAt_SoTheScannerChecksItsDirectory_ButNothingInIt()
    {
        Assert.Equal(DotGit("vendor/lib/.git"), NoticeFor(Rules, $"{Tree}/vendor/lib/.git", false));
        Assert.Equal(DotGit("vendor/lib/.git"), NoticeFor(Rules, $"{Tree}/vendor/lib/.git", true));
        Assert.Null(NoticeFor(Rules, $"{Tree}/vendor/lib/.git/config", true));
    }

    [Fact]
    public void AKeptEntryKeepsOnlyItsExactPath()
    {
        Assert.Equal(DotGit("vendor/lib/.GIT"), NoticeFor(Rules, $"{Tree}/vendor/lib/.GIT", false));
        Assert.Equal(DotGit("vendor/.git"), NoticeFor(Rules, $"{Tree}/vendor/.git", false));
        Assert.Equal(DotGit("vendor/lib/x/.git"), NoticeFor(Rules, $"{Tree}/vendor/lib/x/.git", false));
    }

    [Fact]
    public void AGitDirInTheTreeByAnotherNameIsLeftWhole()
    {
        var rules = new TreeRules(Tree, $"{Tree}/meta/repo.git", []);

        Assert.Null(NoticeFor(rules, $"{Tree}/meta/repo.git", false));
        Assert.Null(NoticeFor(rules, $"{Tree}/meta/repo.git/modules/a/.git", false));
        Assert.Equal(Entry("meta/repo.gitx"), NoticeFor(rules, $"{Tree}/meta/repo.gitx", false));
        Assert.Equal(DotGit(".git"), NoticeFor(rules, $"{Tree}/.git", false));
    }

    [Fact]
    public void WithNoGitDirTheTreesOwnDotGitIsMovedToo()
    {
        var rules = new TreeRules(Tree, null, []);

        Assert.Equal(DotGit(".git"), NoticeFor(rules, $"{Tree}/.git/HEAD", false));
        Assert.Null(rules.KeptGitFileTarget("gitdir: .git/modules/a\n"u8, "sub"u8));
    }

    [Fact]
    public void ATrailingSlashOnTheTreeOrGitDirChangesNothing()
    {
        var rules = new TreeRules($"{Tree}/", $"{Tree}/.git/", []);

        Assert.Equal(Tree, rules.Tree);
        Assert.Null(NoticeFor(rules, $"{Tree}/.git/index", true));
        Assert.Equal(Entry("src"), NoticeFor(rules, $"{Tree}/src", false));
    }

    // .git files

    [Theory]
    [InlineData("gitdir: ../.git/modules/sub\n", "sub", "/work/project/.git/modules/sub")]
    [InlineData("gitdir: ../../.git/modules/a/modules/b\n", "a/b", "/work/project/.git/modules/a/modules/b")]
    [InlineData("gitdir: /work/project/.git/worktrees/wt\n", "wt", "/work/project/.git/worktrees/wt")]
    [InlineData("gitdir: /work/project/.git/worktrees/wt", "wt", "/work/project/.git/worktrees/wt")]
    [InlineData(
        "gitdir: ../../.git/worktrees/wt/modules/a/b\n", "a/b", "/work/project/.git/worktrees/wt/modules/a/b")]
    [InlineData(
        "gitdir: ../../../.git/worktrees/wt/modules/m/modules/deep/inner\n",
        "m/deep/inner",
        "/work/project/.git/worktrees/wt/modules/m/modules/deep/inner")]
    [InlineData("gitdir: .git/modules/top\r\n\n", "", "/work/project/.git/modules/top")]
    [InlineData("gitdir: .git/modules/top \t\n", "", "/work/project/.git/modules/top \t")]
    [InlineData("gitdir: ..//.git//modules/sub/\n", "sub", "/work/project/.git/modules/sub")]
    public void KeepsAFilePointingUnderTheGitDirsModulesOrWorktrees(string content, string directory, string target) =>
        Assert.Equal(
            target, Rules.KeptGitFileTarget(Encoding.UTF8.GetBytes(content), Encoding.UTF8.GetBytes(directory))?.Path);

    [Fact]
    public void GivesTheNamesGitTakesToReachIt()
    {
        var relative = Rules.KeptGitFileTarget("gitdir: ../../.git/modules/a/modules/b\n"u8, "a/b"u8);
        var absolute = Rules.KeptGitFileTarget("gitdir: /work/project/.git/worktrees/wt\n"u8, "wt"u8);

        Assert.NotNull(relative);
        Assert.Equal(2, relative.Up);
        Assert.Equal([".git", "modules", "a", "modules", "b"], relative.Names.Select(Encoding.UTF8.GetString));
        Assert.Equal("modules", relative.Area);
        Assert.Equal(["a", "modules", "b"], relative.Within.Select(Encoding.UTF8.GetString));
        Assert.NotNull(absolute);
        Assert.Null(absolute.Up);
        Assert.Empty(absolute.Names);
        Assert.Equal("worktrees", absolute.Area);
        Assert.Equal(["wt"], absolute.Within.Select(Encoding.UTF8.GetString));
    }

    [Theory]
    [InlineData("gitdir: L/../../.git/modules/sub\n", "a")]
    [InlineData("gitdir: ../x/../.git/modules/sub\n", "a")]
    [InlineData("gitdir: /work/project/a/L/../../.git/modules/sub\n", "a")]
    [InlineData("gitdir: /work/project/.git/modules/x/../y\n", "x")]
    [InlineData("gitdir: ./../.git/modules/sub\n", "sub")]
    [InlineData("gitdir: .././.git/modules/sub\n", "sub")]
    [InlineData("gitdir: ../.git/modules/./sub\n", "sub")]
    [InlineData("gitdir: /work/project/.git/./modules/sub\n", "sub")]
    [InlineData("gitdir: ../../../../.git/modules/sub\n", "sub")]
    [InlineData("gitdir: /work/project/.git/worktrees/wt/x\n", "wt")]
    [InlineData("gitdir: ../.git/worktrees/a/b\n", "wt")]
    [InlineData("gitdir: ../.git/worktrees/a/modules\n", "wt")]
    [InlineData("gitdir: ../.git/worktrees/a/refs/heads\n", "wt")]
    public void MovesAFileWhosePathGitWouldntWrite(string content, string directory) =>
        Assert.Null(Rules.KeptGitFileTarget(Encoding.UTF8.GetBytes(content), Encoding.UTF8.GetBytes(directory)));

    [Theory]
    [InlineData("gitdir: /elsewhere/repo.git\n")]
    [InlineData("gitdir: ../src/d-bare\n")]
    [InlineData("gitdir: /work/project/.git\n")]
    [InlineData("gitdir: /work/project/.git/modules\n")]
    [InlineData("gitdir: /work/project/.git/modules/\n")]
    [InlineData("gitdir: /work/project/.git/worktrees\n")]
    [InlineData("gitdir: /work/project/.git/modulesx/a\n")]
    [InlineData("gitdir: /work/project/.git/modules/../config\n")]
    [InlineData("gitdir: /work/project/.git/modules/a/../../hooks\n")]
    [InlineData("gitdir: ../.git/modules/../../evil\n")]
    [InlineData("gitdir:/work/project/.git/modules/a\n")]
    [InlineData("GITDIR: /work/project/.git/modules/a\n")]
    [InlineData(" gitdir: /work/project/.git/modules/a\n")]
    [InlineData("gitdir: \n")]
    [InlineData("")]
    [InlineData("ref: refs/heads/main\n")]
    public void MovesAnyOtherFile(string content) =>
        Assert.Null(Rules.KeptGitFileTarget(Encoding.UTF8.GetBytes(content), "sub"u8));

    [Fact]
    public void MovesAFileWithANulOrMalformedUtf8()
    {
        Assert.Null(Rules.KeptGitFileTarget("gitdir: ../.git/modules/a\0/../../x\n"u8, "sub"u8));
        Assert.Null(Rules.KeptGitFileTarget([.. "gitdir: ../.git/modules/a"u8, 0xFF, (byte)'\n'], "sub"u8));
    }

    [Fact]
    public void MovesAFileInADirectoryWhoseNameIsntUtf8()
    {
        Assert.Null(Rules.KeptGitFileTarget("gitdir: ../.git/modules/a\n"u8, [(byte)'b', 0xFF]));
        Assert.Null(Rules.KeptGitFileTarget("gitdir: /work/project/.git/modules/a\n"u8, [(byte)'b', 0xFF]));
    }

    // Quarantine names

    [Theory]
    [InlineData(".git", 1ul, ".git.pen-quarantine-0000000000000001")]
    [InlineData(".GIT", 0xFEDCBA9876543210ul, ".GIT.pen-quarantine-fedcba9876543210")]
    [InlineData("git~1", 3ul, "git~1.pen-quarantine-0000000000000003")]
    [InlineData(".git:stream", 2ul, "dotgit.pen-quarantine-0000000000000002")]
    [InlineData("a\\.git", 4ul, "a\\.git.pen-quarantine-0000000000000004")]
    [InlineData(".git:", 5ul, "dotgit.pen-quarantine-0000000000000005")]
    public void NamesAMovedDotGitAfterItself_UnlessThatsStillADotGit(string name, ulong suffix, string expected)
    {
        var moved = TreeRules.QuarantineName(Encoding.UTF8.GetBytes(name), suffix);

        Assert.Equal(expected, Encoding.UTF8.GetString(moved));
        Assert.False(TreePaths.IsDotGit(moved));
    }

    [Fact]
    public void NamesAMovedDotGitWhoseNameIsntUtf8AfterItself()
    {
        byte[] name = [.. ".git"u8, 0xFF];

        var moved = TreeRules.QuarantineName(name, 9);

        Assert.Equal([.. "dotgit"u8, .. ".pen-quarantine-0000000000000009"u8], moved);
        Assert.Equal(
            [.. "x"u8, 0xFF, .. ".pen-quarantine-0000000000000009"u8], TreeRules.QuarantineName([(byte)'x', 0xFF], 9));
    }

    [Fact]
    public void CutsALongNameShortToFitTheLongestName()
    {
        var name = Encoding.UTF8.GetBytes(".git" + new string('.', 251));
        var emoji = Encoding.UTF8.GetBytes(".git " + string.Concat(Enumerable.Repeat("\U0001F600", 62)));

        var moved = TreeRules.QuarantineName(name, 123);
        var movedEmoji = TreeRules.QuarantineName(emoji, 7);

        Assert.Equal(TreeRules.MaxNameBytes, moved.Length);
        Assert.EndsWith(".pen-quarantine-000000000000007b", Encoding.UTF8.GetString(moved), StringComparison.Ordinal);
        Assert.False(TreePaths.IsDotGit(moved));
        Assert.True(movedEmoji.Length <= TreeRules.MaxNameBytes);
        var text = new UTF8Encoding(false, true).GetString(movedEmoji);
        Assert.EndsWith("\U0001F600.pen-quarantine-0000000000000007", text, StringComparison.Ordinal);
    }

    // Paths as bytes

    [Fact]
    public void MapsAKernelPathUnderTheTreesRoot_AndNothingBesideOrAboveIt()
    {
        Assert.True(TreePaths.TryRelativeTo("/w/tree"u8, "/w/tree/big/sub"u8, out var relative));
        Assert.Equal("big/sub"u8.ToArray(), relative);
        Assert.True(TreePaths.TryRelativeTo("/w/tree/"u8, "/w/tree"u8, out relative));
        Assert.Empty(relative);
        Assert.True(TreePaths.TryRelativeTo("/"u8, "/a"u8, out relative));
        Assert.Equal("a"u8.ToArray(), relative);
        Assert.False(TreePaths.TryRelativeTo("/w/tree"u8, "/w/tree2/a"u8, out _));
        Assert.False(TreePaths.TryRelativeTo("/w/tree"u8, "/w"u8, out _));
        Assert.False(TreePaths.TryRelativeTo("/w/tree"u8, "/w/tree/"u8, out _));
        Assert.False(TreePaths.TryRelativeTo("/w/tree"u8, "big (deleted)"u8, out _));
        Assert.Equal(["a"u8.ToArray(), "b"u8.ToArray()], TreePaths.Names("a/b"u8));
        Assert.Empty(TreePaths.Names(""u8));
    }

    [Fact]
    public void JoinsAndSplitsNamesUnderTheTree()
    {
        Assert.Equal(".git"u8.ToArray(), TreePaths.Join([], ".git"u8));
        Assert.Equal("a/b/.git"u8.ToArray(), TreePaths.Join("a/b"u8, ".git"u8));
        var (directory, name) = TreePaths.Split("a/b/.git"u8);
        Assert.Equal("a/b"u8.ToArray(), directory);
        Assert.Equal(".git"u8.ToArray(), name);
        (directory, name) = TreePaths.Split(".git"u8);
        Assert.Empty(directory);
        Assert.Equal(".git"u8.ToArray(), name);
    }

    [Theory]
    [InlineData(new byte[] { 0x2E, 0x67, 0x69, 0x74 }, true)] // .git
    [InlineData(new byte[] { 0x2E, 0x67, 0x69, 0x74, 0xFF }, true)] // .git then a byte that isn't UTF-8
    [InlineData(new byte[] { 0x2E, 0x47, 0x49, 0x54, 0xC3 }, true)] // .GIT then a sequence cut short
    [InlineData(new byte[] { 0x2E, 0x67, 0xFF, 0x69, 0x74 }, false)] // .g, then the name ends for Git
    [InlineData(new byte[] { 0x2E, 0x67, 0x69, 0x74, 0xEF, 0xBF, 0xBD }, false)] // .git then U+FFFD itself
    [InlineData(new byte[] { 0x62, 0x61, 0x64, 0xFF }, false)]
    public void ANameIsADotGitAsGitReadsIt(byte[] name, bool isDotGit) =>
        Assert.Equal(isDotGit, TreePaths.IsDotGit(name));

    [Fact]
    public void FindsTheFirstDotGitOnAPathOfBytes()
    {
        Assert.Equal(8, TreePaths.FirstDotGitEnd("src/.git/x/.git"u8));
        Assert.Equal(-1, TreePaths.FirstDotGitEnd("src/a.git/x"u8));
        Assert.Equal(8, TreePaths.FirstDotGitEnd([(byte)'b', 0xFF, (byte)'/', .. ".GIT"u8, 0xFF, .. "/x"u8]));
    }

    [Fact]
    public void ShowsAPathThatIsntUtf8InQuotes_WithEachByteThatIsntInOctal()
    {
        Assert.Equal("src/a/.git", TreePaths.Display("src/a/.git"u8));
        Assert.Equal("src/\u00e9/\u2603", TreePaths.Display("src/\u00e9/\u2603"u8));
        Assert.Equal("a\\b", TreePaths.Display("a\\b"u8));
        Assert.Equal("\"bad\\377/.git\"", TreePaths.Display([.. "bad"u8, 0xFF, .. "/.git"u8]));
        Assert.Equal(
            "\"a\\\\b\\\"c\\001\u00e9\\303/x\"",
            TreePaths.Display([.. "a\\b\"c\u0001\u00e9"u8, 0xC3, .. "/x"u8]));
        Assert.Equal("\"\\\"quoted\\\"\"", TreePaths.Display("\"quoted\""u8));
    }

    // Names that aren't UTF-8

    [Fact]
    public void ANameThatIsntUtf8IsTakenByItsBytes()
    {
        byte[] bad = [.. "bad"u8, 0xFF];
        byte[] badDotGit = [.. bad, .. "/.git"u8];
        byte[] dotGitThenBad = [.. "src/.git"u8, 0xFF];

        Assert.Equal(new TreeNotice(TreeNoticeKind.Entry, bad, 0), Rules.NoticeFor(bad, false, 0));
        Assert.Equal(new TreeNotice(TreeNoticeKind.DotGit, badDotGit, 0), Rules.NoticeFor(badDotGit, true, 0));
        // Git reads a name up to its first byte that isn't UTF-8.
        Assert.Equal(new TreeNotice(TreeNoticeKind.DotGit, dotGitThenBad, 0), Rules.NoticeFor(dotGitThenBad, true, 0));
        Assert.Null(Rules.NoticeFor([.. bad, .. "/main.c"u8], true, 0));
    }

    [Fact]
    public void AChangeIsStampedWithWhenItWasQueued() =>
        Assert.Equal(
            new TreeNotice(TreeNoticeKind.Entry, "src"u8.ToArray(), 42),
            Rules.NoticeFor("src"u8, false, 42));

    private static readonly TreeRules HostRules = new(
        "/work/ws", null, ["clone/.git"], null, ["/src/a/.git", "/src/b/.git"], ["/links/issue"]);

    [Theory]
    [InlineData("gitdir: /src/a/.git/worktrees/x\n", "wt", "/src/a/.git", "x")]
    [InlineData("gitdir: /src/b/.git/worktrees/x", "", "/src/b/.git", "x")]
    [InlineData("gitdir: ../../../src/a/.git/worktrees/y\n", "wt", "/src/a/.git", "y")]
    public void FindsTheEntryOfALinkedWorktreeHostGitAddedOfAServedCommonDir(
        string content, string directory, string commonDir, string entry)
    {
        var target = HostRules.HostWorktreeTarget(
            Encoding.UTF8.GetBytes(content), Encoding.UTF8.GetBytes(directory), ".git"u8);

        Assert.NotNull(target);
        Assert.Equal(new HostWorktreeEntry(commonDir, entry), target.Entry);
        Assert.Equal(directory.Length == 0 ? "/work/ws/.git" : $"/work/ws/{directory}/.git", target.GitFile);
        Assert.Null(target.LinkDir);
    }

    [Fact]
    public void FindsTheSymlinkALinkedWorktreesFileLeadsThroughInADirectoryOfSymlinks()
    {
        var target = HostRules.HostWorktreeTarget("gitdir: /links/issue/a\n"u8, "a"u8, ".git"u8);

        Assert.NotNull(target);
        Assert.Null(target.Entry);
        Assert.Equal("/links/issue", target.LinkDir);
        Assert.Equal("a", target.LinkName);
        var issue = new HostWorktreeEntry("/src/a/.git", "issue");
        Assert.Equal(issue, HostRules.EntryOfLink("/links/issue", "/src/a/.git/worktrees/issue"u8));
        Assert.Equal(issue, HostRules.EntryOfLink("/links/issue", "../../src/a/.git/worktrees/issue"u8));
        Assert.Null(HostRules.EntryOfLink("/links/issue", "/src/a/.git/worktrees/issue/x"u8));
        Assert.Null(HostRules.EntryOfLink("/links/issue", "/src/a/./.git/worktrees/issue"u8));
        Assert.Null(HostRules.EntryOfLink("/links/issue", "/src/c/.git/worktrees/issue"u8));
        Assert.Null(HostRules.EntryOfLink("/links/issue", "x/../../../src/a/.git/worktrees/issue"u8));
    }

    [Theory]
    [InlineData("gitdir: /links/other/a\n", "a")]
    [InlineData("gitdir: /src/c/.git/worktrees/x\n", "a")]
    [InlineData("gitdir: /src/a/.git/worktrees\n", "a")]
    [InlineData("gitdir: /src/a/.git/worktrees/x/y\n", "a")]
    [InlineData("gitdir: /src/a/.git/worktrees/./x\n", "a")]
    [InlineData("gitdir: /src/a/.git/worktrees/z/../x\n", "a")]
    [InlineData("gitdir: L/../../src/a/.git/worktrees/x\n", "a")]
    [InlineData("gitdir: /src/a/.git/worktrees/x\n", "clone")]
    [InlineData("gitdir: /src/a/.git/worktrees/x\n", "clone/sub")]
    [InlineData("gitdir: /src/a/.git/worktrees/x\u0000\n", "a")]
    [InlineData("/src/a/.git/worktrees/x\n", "a")]
    public void LeavesAnyOtherFileToBeMoved(string content, string directory) =>
        Assert.Null(HostRules.HostWorktreeTarget(
            Encoding.UTF8.GetBytes(content), Encoding.UTF8.GetBytes(directory), ".git"u8));

    [Fact]
    public void ChecksTheEntryLeadsBackToTheFileAndToItsCommonDir()
    {
        var entry = new HostWorktreeEntry("/src/a/.git", "x");

        Assert.True(TreeRules.LeadsBack("/work/ws/a/.git\n"u8, entry, "/work/ws/a/.git"));
        Assert.True(TreeRules.LeadsBack("../../../../../work/ws/a/.git\n"u8, entry, "/work/ws/a/.git"));
        Assert.False(TreeRules.LeadsBack("/work/ws/b/.git\n"u8, entry, "/work/ws/a/.git"));
        Assert.False(TreeRules.LeadsBack("/work/ws/b/../a/.git\n"u8, entry, "/work/ws/a/.git"));
        Assert.True(TreeRules.IsCommonDirOfEntry("../..\n"u8));
        Assert.False(TreeRules.IsCommonDirOfEntry("../../..\n"u8));
        Assert.False(TreeRules.IsCommonDirOfEntry("/src/a/.git\n"u8));
    }
}
