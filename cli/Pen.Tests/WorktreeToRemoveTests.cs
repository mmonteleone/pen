using System.Text;

namespace Pen.Tests;

/// <summary>
/// Which worktree pen worktree remove may remove: a linked worktree of this repo, named by its own path, with no other
/// checkout or sandbox dir inside it and outside other repos' sandboxes. Reads files only: nothing here removes
/// anything.
/// </summary>
public sealed class WorktreeToRemoveTests : IDisposable
{
    private const string MacOSOnly = "only Git on macOS converts its arguments' Unicode form (core.precomposeunicode)";

    // "te" with an acute accent, decomposed (NFD) as a name can be stored, and precomposed (NFC) as Git on macOS
    // takes its arguments.
    private const string Nfd = "te\u0301", Nfc = "t\u00e9";

    private static readonly Dictionary<string, string> NoUserConfig = new()
    {
        ["GIT_CONFIG_GLOBAL"] = "/dev/null",
        ["GIT_CONFIG_NOSYSTEM"] = "1",
    };

    private readonly TempDir _t = new();
    private readonly HostEnv _host;
    private readonly string _repo;

    public WorktreeToRemoveTests()
    {
        _host = _t.Host();
        Directory.CreateDirectory(_host.Home);
        _repo = Git.Repo(_t.Sub("repo"));
    }

    public void Dispose() => _t.Dispose();

    private Project Project => Project.Resolve(_repo, _host);

    private string At(string name) => Path.Combine(_t.Path, name);

    private string Entry(string name) => Path.Combine(_repo, ".git", "worktrees", name);

    private string AddWorktree(string path)
    {
        Git.Run(_repo, "worktree", "add", "-q", "--detach", path);
        return path;
    }

    private WorktreeToRemove Find(string given, string? start = null) =>
        WorktreeToRemove.Find(given, start ?? _repo, _host, Project);

    private string Refused(string given, string? start = null) =>
        Assert.Throws<PenException>(() => Find(given, start)).Text();

    /// <summary>Finds <paramref name="given"/> and runs both checks of what's around it, as the command does.</summary>
    private WorktreeToRemove Checked(string given)
    {
        var worktree = Find(given);
        worktree.RequireNothingInside(Project, SandboxTrees.Find(_host));
        worktree.RequireOutsideOtherSandboxes(SandboxTrees.FindOthers(_host, Project.Key));
        return worktree;
    }

    private string RefusedAround(string given) => Assert.Throws<PenException>(() => Checked(given)).Text();

    /// <summary>Records <paramref name="dirs"/> as the sandbox dirs of the project <paramref name="key"/>.</summary>
    private void RecordSandboxDirs(string key, params string[] dirs)
    {
        var runtime = Directory.CreateDirectory(_host.GetRuntimeDir(key)).FullName;
        File.WriteAllLines(Path.Combine(runtime, ProjectRuntime.SandboxDirsFile), dirs);
    }

    [Fact]
    public void ALinkedWorktree_IsFound_ByItsRealPath_WithItsEntry_FromAnyCheckoutOfTheRepo()
    {
        var wt = AddWorktree(At("wt"));
        var other = AddWorktree(At("other"));
        File.CreateSymbolicLink(At("parent-link"), _t.Path);
        var expected = new WorktreeToRemove(wt, Entry("wt"), IsGone: false);

        Assert.Equal(expected, Find("../wt"));
        Assert.Equal(expected, Find("../wt/"));
        Assert.Equal(expected, Find(Path.Combine(At("parent-link"), "wt")));
        Assert.Equal(expected, Find(".", start: wt));
        Assert.Equal(expected, WorktreeToRemove.Find("../wt", other, _host, Project.Resolve(other, _host)));
        Assert.Equal(expected, Checked("../wt"));
    }

    [Fact]
    public void TheMainCheckout_IsNeverRemoved()
    {
        var wt = AddWorktree(At("wt"));

        Assert.Contains("it's the repo's main checkout, which pen never removes", Refused("."));
        var fromWorktree = Assert.Throws<PenException>(
            () => WorktreeToRemove.Find("../repo", wt, _host, Project.Resolve(wt, _host))).Message;
        Assert.Contains("it's the repo's main checkout, which pen never removes", fromWorktree);
    }

    [Fact]
    public void ASymlinkToAWorktree_IsRefused_NamingWhereItLeads()
    {
        var wt = AddWorktree(At("wt"));
        File.CreateSymbolicLink(At("link"), wt);

        var message = Refused("../link");

        Assert.Contains($"refusing to remove the worktree {At("link")}: it's a symlink: name the worktree itself ({wt})", message);
    }

    [Fact]
    public void WhatIsntALinkedWorktreeOfThisRepo_IsRefused()
    {
        _t.Sub("plain");
        File.WriteAllText(At("file"), "");
        var otherRepo = Git.Repo(_t.Sub("other-repo"));
        Git.Run(otherRepo, "worktree", "add", "-q", "--detach", At("other-wt"));

        Assert.Contains("it isn't a linked worktree", Refused("../plain"));
        Assert.Contains("it isn't a directory", Refused("../file"));
        Assert.Contains("it's a main checkout, which pen never removes", Refused("../other-repo"));
        Assert.Contains("it's a worktree of another repo", Refused("../other-wt"));
        Assert.Contains("it names no directory", Refused("/"));
        Assert.Contains("can't be resolved", Refused("../no-such-parent/wt"));
    }

    [Fact]
    public void AnEntryWhoseGitdirNamesAnotherDirectory_IsRefused_ThoughItsGitLeadsToTheWorktree()
    {
        // Git deletes the directory the gitdir names, so a .git symlink there would have it delete that one.
        var wt = AddWorktree(At("wt"));
        var decoy = _t.Sub("decoy");
        File.CreateSymbolicLink(Path.Combine(decoy, ".git"), Path.Combine(wt, ".git"));
        File.WriteAllText(Path.Combine(Entry("wt"), "gitdir"), Path.Combine(decoy, ".git") + "\n");
        Assert.Equal(Path.Combine(_repo, ".git"), RepoScan.ResolveWorktree(Path.Combine(wt, ".git")));

        Assert.Contains($"the gitdir in its entry {Entry("wt")} doesn't name {wt}/.git exactly, as Git writes it",
            Refused("../wt"));
    }

    private string Gitdir(string name) => Path.Combine(Entry(name), "gitdir");

    /// <summary>
    /// Git deletes the path the gitdir names as text, never resolved, and finds the entry by that text, so only what
    /// Git writes there names the worktree for certain.
    /// </summary>
    [Theory]
    [InlineData("{wt}/./.git")]
    [InlineData("{wt}//.git")]
    [InlineData("{wt}/../wt/.git")]
    [InlineData("{link}/wt/.git")]
    [InlineData("{wt}/.git/")]
    [InlineData("../../../../wt/./.git")]
    [InlineData("../../../../link/wt/.git")]
    public void AGitdirThatIsntExactlyWhatGitWritesForTheWorktree_IsRefused(string gitdir)
    {
        var wt = AddWorktree(At("wt"));
        File.CreateSymbolicLink(At("link"), _t.Path);
        File.WriteAllText(Gitdir("wt"), gitdir.Replace("{wt}", wt).Replace("{link}", At("link")) + "\n");

        var message = Refused("../wt");

        // Where realpath(3) refuses a file named with a trailing "/" (Linux, not macOS), the entry doesn't even
        // lead back to the worktree's .git file, which is refused first.
        if (gitdir == "{wt}/.git/" && !OperatingSystem.IsMacOS())
        {
            Assert.Contains("its .git file is missing or doesn't lead to a valid entry", message);
            return;
        }
        Assert.Contains($"the gitdir in its entry {Entry("wt")} doesn't name {wt}/.git exactly, as Git writes it", message);
        Assert.Contains("run git worktree repair in it", message);
    }

    [Fact]
    public void AGitdirAsGitWritesIt_WithACarriageReturn_OrRelative_IsTaken()
    {
        var wt = AddWorktree(At("wt"));
        File.WriteAllText(Gitdir("wt"), wt + "/.git\r\n");
        Git.Run(_repo, "-c", "worktree.useRelativePaths=true", "worktree", "add", "-q", "--detach", At("rel"));

        Assert.Equal(new WorktreeToRemove(wt, Entry("wt"), IsGone: false), Find("../wt"));
        Assert.Equal("../../../../rel/.git\n", File.ReadAllText(Gitdir("rel")));
        Assert.Equal(new WorktreeToRemove(At("rel"), Entry("rel"), IsGone: false), Find("../rel"));
        Assert.Equal(new WorktreeToRemove(wt, Entry("wt"), IsGone: false), Find("../wt"));
    }

    /// <summary>
    /// Git takes the one entry whose path ends with the path it's given, after a "/", without resolving anything:
    /// another entry that matches could have Git remove it, or what a symlink in its path leads to.
    /// </summary>
    [Theory]
    [InlineData("{repo}/evil/{wt}/.git")]
    [InlineData("{wt}/.git")]
    [InlineData("{upper}/.git")]
    [InlineData("../../../../wt/.git")]
    [InlineData("../../../../link/wt/.git")]
    public void AnotherEntryGitCouldTakeForIt_IsRefused(string gitdir)
    {
        var wt = AddWorktree(At("wt"));
        AddWorktree(At("b"));
        File.CreateSymbolicLink(At("link"), _t.Path);
        File.WriteAllText(Gitdir("b"),
            gitdir.Replace("{repo}", _repo).Replace("{wt}", wt).Replace("{upper}", wt.ToUpperInvariant()) + "\n");

        var message = Refused("../wt");

        Assert.Contains($"git worktree remove could take the entry {Entry("b")} for it", message);
    }

    [Fact]
    public void AnEntryPenCantReadAsGitDoes_IsRefused_AndOneGitPassesOver_IsToo()
    {
        var wt = AddWorktree(At("wt"));
        var b = AddWorktree(At("b"));
        var expected = new WorktreeToRemove(wt, Entry("wt"), IsGone: false);
        // Git passes over an entry with no gitdir, or an empty one, and a file in .git/worktrees.
        File.Delete(Gitdir("b"));
        Assert.Equal(expected, Find("../wt"));
        File.WriteAllText(Gitdir("b"), "");
        File.WriteAllText(Path.Combine(_repo, ".git", "worktrees", ".DS_Store"), "");
        Assert.Equal(expected, Find("../wt"));

        File.Delete(Gitdir("b"));
        File.WriteAllText(At("elsewhere"), wt + "/.git\n");
        File.CreateSymbolicLink(Gitdir("b"), At("elsewhere"));
        Assert.Contains($"{Gitdir("b")} isn't a regular file of a reasonable size", Refused("../wt"));
        File.Delete(Gitdir("b"));
        Directory.CreateDirectory(Gitdir("b"));
        Assert.Contains($"{Gitdir("b")} isn't a regular file of a reasonable size", Refused("../wt"));
        Directory.Delete(Gitdir("b"));
        File.WriteAllText(Gitdir("b"), b + "/.git\n");
        if (Native.GetUid() != 0)
        {
            File.SetUnixFileMode(Gitdir("b"), UnixFileMode.None);
            Assert.Contains($"pen can't read {Gitdir("b")}", Refused("../wt"));
            File.SetUnixFileMode(Gitdir("b"), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        Assert.Equal(expected, Find("../wt"));

        Directory.CreateSymbolicLink(Path.Combine(_repo, ".git", "worktrees", "c"), Entry("b"));
        Assert.Contains($"{Path.Combine(_repo, ".git", "worktrees", "c")} is a symlink", Refused("../wt"));
    }

    /// <summary>
    /// Git takes the gitdir as a C string, up to its first NUL: an absolute one with a NUL can name the target to Git
    /// and not to Pen, and a relative one is no path .NET resolves.
    /// </summary>
    [Theory]
    [InlineData("{wt}{nul}/elsewhere/.git")]
    [InlineData("../../../../wt{nul}/.git")]
    public void AnotherEntrysGitdirWithANul_IsRefused_AbsoluteOrRelative(string gitdir)
    {
        var wt = AddWorktree(At("wt"));
        AddWorktree(At("b"));
        File.WriteAllText(Gitdir("b"), gitdir.Replace("{wt}", wt).Replace("{nul}", "\0") + "\n");

        Assert.Contains($"{Gitdir("b")} holds a NUL byte", Refused("../wt"));
    }

    /// <summary>
    /// Git folds case with the locale's strcasecmp, which on macOS in a UTF-8 locale folds bytes that aren't UTF-8 as
    /// Latin-1 ("é", C3 A9, matches E3 A9): Pen can't compare such a gitdir as Git does, the target's or another's.
    /// (A target that's still there with such a gitdir is refused before, as its .git file doesn't lead back.)
    /// </summary>
    [Theory]
    [InlineData("wt", true)]
    [InlineData("b", false)]
    [InlineData("b", true)]
    public void AGitdirThatIsntValidUtf8_IsRefused_TheTargetsOrAnothers(string name, bool gone)
    {
        var wt = AddWorktree(At("wt"));
        AddWorktree(At("b"));
        File.WriteAllBytes(Gitdir(name), [.. Encoding.UTF8.GetBytes(At("t")), 0xE3, 0xA9, .. "/.git\n"u8]);
        if (gone)
            Directory.Move(wt, At("moved"));

        var message = Refused("../wt");

        Assert.Contains($"{Gitdir(name)} isn't valid UTF-8", message);
        Assert.Contains("run git worktree repair or prune", message);
    }

    /// <summary>
    /// Git resolves a relative gitdir with strbuf_realpath_forgiving, which keeps a missing component and still
    /// follows the symlinks after it, dangling ones too: what doesn't resolve with realpath(3) is refused, whether it
    /// would lead Git to the target (a dangling link to it once it's gone, or one reached through "missing/..") or
    /// not.
    /// </summary>
    [Theory]
    [InlineData("L/.git", "{wt}", true)]
    [InlineData("missing/../L/.git", "{wt}", false)]
    [InlineData("L/.git", "{nowhere}", false)]
    public void AnotherEntrysRelativeGitdirThatDoesntResolve_IsRefused(string gitdir, string link, bool gone)
    {
        var wt = AddWorktree(At("wt"));
        AddWorktree(At("b"));
        File.CreateSymbolicLink(Path.Combine(Entry("b"), "L"),
            link.Replace("{wt}", wt).Replace("{nowhere}", At("nowhere")));
        File.WriteAllText(Gitdir("b"), gitdir + "\n");
        if (gone)
            Directory.Move(wt, At("moved"));

        var message = Refused("../wt");

        Assert.Contains($"{Gitdir("b")} holds a relative path that doesn't resolve", message);
        Assert.Contains("run git worktree repair or prune", message);
    }

    /// <summary>
    /// Points <paramref name="name"/>'s entry at &lt;temp&gt;/X/ and then <paramref name="path"/> whole, a symlink
    /// there to <paramref name="worktree"/>: Git's suffix match takes the entry for an argument that path ends with,
    /// and validate_worktree passes through the symlink.
    /// </summary>
    private void PointEntryThroughLookalike(string name, string worktree, string path)
    {
        var lookalike = At("X") + "/" + path;
        Directory.CreateDirectory(Path.GetDirectoryName(lookalike)!);
        Directory.CreateSymbolicLink(lookalike, worktree);
        File.WriteAllText(Gitdir(name), lookalike + "/.git\n");
    }

    /// <summary>
    /// A target whose name is stored decomposed, so its real path is too, with another entry naming its path
    /// precomposed through a symlink: Git on macOS, converting its argument to form C, would take the other one.
    /// </summary>
    /// <returns>The target's path, as stored.</returns>
    private string PlantPrecomposedLookalike()
    {
        var target = At(Nfd);
        Git.Run(_repo, "-c", "core.precomposeunicode=false", "worktree", "add", "-q", "--detach", target);
        var other = AddWorktree(At("w2"));
        PointEntryThroughLookalike("w2", other, At(Nfc));
        return target;
    }

    [Fact]
    public void OnMacOS_ATargetNotInFormC_IsRefused_ThoughGitWroteItsEntry_AndGoneToo()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), MacOSOnly);
        var target = PlantPrecomposedLookalike();
        Assert.Equal(target, Native.RealPath(At(Nfc)));

        Assert.Contains("isn't in Unicode normalization form C", Refused("../" + Nfd));
        Assert.Contains("isn't in Unicode normalization form C", Refused("../" + Nfc));

        Directory.Move(target, At("moved"));
        Assert.Contains("isn't in Unicode normalization form C", Refused("../" + Nfd));
        // Named precomposed, the target's entry and the lookalike both name it.
        Assert.Contains("several of the repo's worktree entries name it", Refused("../" + Nfc));
    }

    [Fact]
    public void OnMacOS_AnotherEntryNamingTheTargetInAnotherUnicodeForm_IsRefused()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), MacOSOnly);
        var target = AddWorktree(At(Nfc));
        var other = AddWorktree(At("w2"));
        Assert.Equal(target, Native.RealPath(target));
        PointEntryThroughLookalike("w2", other, At(Nfd));

        Assert.Contains($"git worktree remove could take the entry {Entry("w2")} for it", Refused("../" + Nfc));
    }

    [Fact]
    public void OnLinux_ADecomposedName_IsFound_AsGitComparesBytesThere()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "Linux file systems and Git keep NFC and NFD spellings apart");
        var target = AddWorktree(At(Nfd));
        var entry = RepoScan.ReadWorktreeEntry(Path.Combine(target, ".git"))!;

        Assert.Equal(new WorktreeToRemove(target, entry, IsGone: false), Find("../" + Nfd));
    }

    /// <summary>
    /// The call pen worktree remove makes takes the entry of the path Pen passes, where plain Git on macOS takes the
    /// lookalike: checked with git worktree lock, which looks the path up as remove does (find_worktree).
    /// </summary>
    [Fact]
    public void OnMacOS_TheRemoveCall_TakesTheEntryOfThePathPenPasses_WherePlainGitTakesTheLookalike()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), MacOSOnly);
        var target = PlantPrecomposedLookalike();
        var entry = RepoScan.ReadWorktreeEntry(Path.Combine(target, ".git"))!;
        var command = new WorktreeRemoveCommand(_host, Project, _repo, TimeProvider.System) { GitEnv = NoUserConfig };
        var removeCall = command.CreateGit(new WorktreeToRemove(target, entry, IsGone: false));
        var plain = new HostGit(_repo, [], NoUserConfig);
        string[] lockArgs = ["worktree", "lock", "--end-of-options", target];
        string[] unlockArgs = ["worktree", "unlock", "--end-of-options", target];

        Assert.Equal("true", plain.ReadOutput("config", "--get", "core.precomposeunicode"));
        plain.ReadOutput(lockArgs);
        Assert.True(IsLocked(Entry("w2")));
        Assert.False(IsLocked(entry));
        plain.ReadOutput(unlockArgs);

        removeCall.ReadOutput(lockArgs);
        Assert.True(IsLocked(entry));
        Assert.False(IsLocked(Entry("w2")));
        removeCall.ReadOutput(unlockArgs);
        Assert.False(IsLocked(entry));
        // A -c setting reaches the Git that Git runs (git status, for remove) through GIT_CONFIG_PARAMETERS.
        var child = removeCall.WithConfig(["-c", "alias.precompose=!git config --get core.precomposeunicode"]);
        Assert.Equal("false", child.ReadOutput("precompose"));
    }

    /// <summary>
    /// In a UTF-8 locale macOS's strcasecmp folds bytes as Latin-1 too, so with core.ignorecase on Git takes an entry
    /// whose gitdir has E3 A9 where the path it's given has "é" (C3 A9). The remove call runs with LC_ALL=C, whatever
    /// Pen's own locale, so Git folds ASCII letters only, and so does the git status it runs.
    /// </summary>
    [Fact]
    public void OnMacOS_TheRemoveCall_DoesntFoldBytesThatArentUtf8_WherePlainGitInAUtf8LocaleDoes()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "only macOS's libc folds bytes as Latin-1 in a UTF-8 locale");
        var wt = AddWorktree(At("wt"));
        AddWorktree(At("b"));
        File.WriteAllBytes(Gitdir("b"), [.. Encoding.UTF8.GetBytes(At("t")), 0xE3, 0xA9, .. "/.git\n"u8]);
        var utf8Locale = new Dictionary<string, string>(NoUserConfig) { ["LC_ALL"] = "en_US.UTF-8" };
        var command = new WorktreeRemoveCommand(_host, Project, _repo, TimeProvider.System) { GitEnv = utf8Locale };
        var removeCall = command.CreateGit(new WorktreeToRemove(wt, Entry("wt"), IsGone: false));
        var plain = new HostGit(_repo, [], utf8Locale);
        string[] lockArgs = ["worktree", "lock", "--end-of-options", At(Nfc)];
        Assert.SkipUnless(plain.ReadOutput("config", "--get", "core.ignorecase") == "true",
            "Git folds case only with core.ignorecase on, as git init sets it on a case-insensitive file system");

        plain.ReadOutput(lockArgs);
        Assert.True(IsLocked(Entry("b")));
        plain.ReadOutput(["worktree", "unlock", "--end-of-options", At(Nfc)]);
        Assert.False(IsLocked(Entry("b")));

        var result = removeCall.Run(lockArgs);
        Assert.False(result.Ok);
        Assert.Contains("is not a working tree", result.Stderr);
        Assert.False(IsLocked(Entry("b")));
        Assert.False(IsLocked(Entry("wt")));
        // The locale reaches the Git that Git runs (git status, for remove) through the environment.
        var child = removeCall.WithConfig(["-c", "alias.locale=!echo \"$LC_ALL\""]);
        Assert.Equal("C", child.ReadOutput("locale"));
    }

    private static bool IsLocked(string entry) => File.Exists(Path.Combine(entry, "locked"));

    [Fact]
    public void AGoneWorktree_WhoseEntryIsntAsGitWritesIt_OrThatAnotherEntryMatches_IsRefused()
    {
        var wt = AddWorktree(At("wt"));
        AddWorktree(At("b"));
        Directory.Move(wt, At("moved"));

        File.WriteAllText(Gitdir("wt"), wt + "\n");
        Assert.Contains($"the gitdir in the entry {Entry("wt")} that names it doesn't name {wt}/.git exactly",
            Refused("../wt"));
        File.WriteAllText(Gitdir("wt"), wt + "/./.git\n");
        Assert.Contains("no worktree of this repo is registered there", Refused("../wt"));

        File.WriteAllText(Gitdir("wt"), wt + "/.git\n");
        Assert.Equal(new WorktreeToRemove(wt, Entry("wt"), IsGone: true), Find("../wt"));
        File.WriteAllText(Gitdir("b"), _repo + "/evil/" + wt + "/.git\n");
        Assert.Contains("several of the repo's worktree entries name it", Refused("../wt"));
    }

    [Fact]
    public void AWorktreeWhoseDirectoryIsGone_IsFoundByItsEntry_AndAPathNoEntryNames_IsRefused()
    {
        var wt = AddWorktree(At("wt"));
        Directory.Move(wt, At("moved"));

        Assert.Equal(new WorktreeToRemove(wt, Entry("wt"), IsGone: true), Find("../wt"));
        Assert.Equal(new WorktreeToRemove(wt, Entry("wt"), IsGone: true), Checked("../wt"));
        Assert.Contains("it doesn't exist, and no worktree of this repo is registered there", Refused("../nothing"));
    }

    [Fact]
    public void AnotherWorktreeInsideIt_IsRefused_ByItsEntry()
    {
        var outer = AddWorktree(At("outer"));
        AddWorktree(Path.Combine(outer, "inner"));

        var message = RefusedAround("../outer");

        Assert.Contains($"the worktree whose entry is {Entry("inner")} is inside it", message);
        Assert.Equal(Path.Combine(outer, "inner"), Find("../outer/inner").Dir);
        Checked("../outer/inner");
    }

    [Fact]
    public void AnotherWorktreeInsideIt_WhoseEntryIsGone_IsStillRefused_ByTheRecordOfItsSessions()
    {
        // An agent can delete an entry made after its session started; the record of where sessions ran stays.
        var outer = AddWorktree(At("outer"));
        var inner = AddWorktree(Path.Combine(outer, "inner"));
        Directory.Delete(Entry("inner"), recursive: true);
        RecordSandboxDirs(Project.Key, outer, inner);

        var message = RefusedAround("../outer");

        Assert.Contains($"{inner}, where a sandbox writes, is inside it", message);
    }

    [Fact]
    public void TheMainCheckoutInsideIt_IsRefused()
    {
        var wt = AddWorktree(At("wt"));
        var worktree = Find("../wt");
        var mainInside = Project with { RepoDir = Path.Combine(wt, "main") };

        var message = Assert.Throws<PenException>(
            () => worktree.RequireNothingInside(mainInside, SandboxTrees.Find(_host))).Message;

        Assert.Contains($"the repo's main checkout {Path.Combine(wt, "main")} is inside it", message);
    }

    [Fact]
    public void TheReposGitDirInsideIt_OrBeingIt_IsRefused()
    {
        var wt = AddWorktree(At("wt"));
        var worktree = Find("../wt");
        var inside = Path.Combine(wt, "sub", ".git");

        foreach (var common in new[] { inside, wt, wt.ToUpperInvariant() })
        {
            var message = Assert.Throws<PenException>(() => worktree.RequireNothingInside(
                Project with { CommonGitDir = common }, SandboxTrees.Find(_host))).Message;
            Assert.Contains($"the repo's git dir {common} is inside it, or is it", message);
        }
    }

    [Fact]
    public void AnotherReposSandboxDirInsideIt_IsRefused_ButItsOwnRecordIsnt()
    {
        var wt = AddWorktree(At("wt"));
        RecordSandboxDirs(Project.Key, _repo, wt);
        Checked("../wt");

        RecordSandboxDirs("pen-other-12345678", Path.Combine(wt, "vendor", "lib"));

        Assert.Contains($"{Path.Combine(wt, "vendor", "lib")}, where a sandbox writes, is inside it",
            RefusedAround("../wt"));
    }

    [Fact]
    public void AWorktreeInsideAnotherReposSandboxDir_IsRefused_ButInsideOneOfThisReposIsnt()
    {
        var parent = _t.Sub("parent");
        AddWorktree(Path.Combine(parent, "wt"));
        RecordSandboxDirs(Project.Key, parent);
        Checked(Path.Combine(parent, "wt"));

        RecordSandboxDirs("pen-other-12345678", parent);

        Assert.Contains("it's inside a directory another repo's sandbox writes",
            RefusedAround(Path.Combine(parent, "wt")));
    }

    [Fact]
    public void AWorktreeAnotherReposSessionRanIn_IsRefused()
    {
        var wt = AddWorktree(At("wt"));
        RecordSandboxDirs("pen-other-12345678", wt);

        Assert.Contains("it's inside a directory another repo's sandbox writes", RefusedAround("../wt"));
    }

    [Fact]
    public void AnUnreadableRecord_IsRefused_SinceWhatItNamesIsntKnown()
    {
        AddWorktree(At("wt"));
        var runtime = Directory.CreateDirectory(_host.GetRuntimeDir("pen-other-12345678")).FullName;
        Directory.CreateDirectory(Path.Combine(runtime, ProjectRuntime.SandboxDirsFile));

        Assert.Contains("so it can't tell whether a directory a sandbox writes is inside it", RefusedAround("../wt"));
    }
}
