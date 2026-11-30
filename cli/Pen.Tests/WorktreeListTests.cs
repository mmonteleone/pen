using System.Text;

namespace Pen.Tests;

/// <summary>
/// pen worktree list on fixture repos: read from the common git dir's files, never through a link, with garbage
/// tolerated and escaped. Takes a session lock and captures the console: runs alone, with the other lock tests.
/// </summary>
[Collection(nameof(LockAndProcessTests))]
public sealed class WorktreeListTests : IDisposable
{
    private readonly TempDir _t = new();
    private readonly HostEnv _host;
    private readonly string _repo;

    public WorktreeListTests()
    {
        _host = _t.Host();
        _repo = Git.Repo(_t.Sub("repo"));
    }

    public void Dispose() => _t.Dispose();

    private string Common => Path.Combine(_repo, ".git");

    private string Entry(string name) => Path.Combine(Common, "worktrees", name);

    private string AddWorktree(string name, params string[] options)
    {
        var dir = Path.Combine(_t.Path, name);
        Git.Run(_repo, ["worktree", "add", "-q", .. options, dir]);
        return dir;
    }

    private sealed record Listing(int ExitCode, string Stdout, string Stderr);

    private Listing List(string dir, bool showHeader = false)
    {
        var project = Project.Resolve(dir, _host);
        var (stdout, stderr) = (Console.Out, Console.Error);
        var (output, errors) = (new StringWriter(), new StringWriter());
        Console.SetOut(output);
        Console.SetError(errors);
        try
        {
            var code = new WorktreeListCommand(_host, project).Run(showHeader);
            return new(code, output.ToString(), errors.ToString());
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }

    /// <summary>Opens a session in <paramref name="dir"/> as pen ps sees one: open, its lock held.</summary>
    private FileLock OpenSession(string dir)
    {
        var key = Project.ComputeKey(_repo);
        var session = new SessionDir(key, Path.Combine(_host.GetRuntimeDir(key), "sessions", "12345678"));
        Directory.CreateDirectory(session.Path);
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={dir}\nPEN_PROJECT={key}\n");
        File.WriteAllText(session.ComposeFile, "");
        return FileLock.TryTake(session.LockFile, exclusive: true)!;
    }

    [Fact]
    public void ListsTheMainCheckoutThenEachWorktree_WithItsBranchAndWhetherASessionRuns()
    {
        var feat = AddWorktree("feat", "-b", "feat");
        var detached = AddWorktree("detached", "--detach");
        var gone = AddWorktree("gone", "-b", "gone");
        File.Delete(Path.Combine(gone, ".git"));
        Directory.Delete(gone);
        var bad = AddWorktree("bad", "-b", "bad");
        File.WriteAllBytes(Path.Combine(Entry("bad"), "gitdir"), [0xff, 0xfe, (byte)'\n']);
        File.WriteAllText(Path.Combine(Entry("bad"), "HEAD"), "garbage\n");
        using var session = OpenSession(feat);

        var listing = List(_repo);

        Assert.Equal(0, listing.ExitCode);
        Assert.Equal("", listing.Stderr);
        Assert.Equal(
            $"{_repo}\tmain\tidle\n" +
            $"{detached}\t(detached)\tidle\n" +
            $"{feat}\tfeat\trunning\n" +
            $"{gone}\tgone\tprunable\n" +
            $"{Entry("bad")}\t(unknown)\tunreadable\n",
            listing.Stdout);
        Assert.True(Directory.Exists(bad));
    }

    [Fact]
    public void TheTableStartsWithItsHeader_UnlessItsLeftOut()
    {
        var feat = AddWorktree("feat", "-b", "feat");

        Assert.Equal($"PATH\tBRANCH\tSTATE\n{_repo}\tmain\tidle\n{feat}\tfeat\tidle\n", List(_repo, showHeader: true).Stdout);
        Assert.Equal($"{_repo}\tmain\tidle\n{feat}\tfeat\tidle\n", List(_repo, showHeader: false).Stdout);
    }

    [Fact]
    public void OnATerminal_TheColumnsAreAligned_UnderTheirHeadings()
    {
        var feat = AddWorktree("feat", "-b", "feat");
        var width = Math.Max(_repo.Length, feat.Length);

        Out.UseTerminals(stdoutIsTerminal: true, stderrIsTerminal: false, noColor: "1", term: null);
        try
        {
            Assert.Equal(
                $"{"PATH".PadRight(width)}  BRANCH  STATE\n" +
                $"{_repo.PadRight(width)}  main    idle\n" +
                $"{feat.PadRight(width)}  feat    idle\n",
                List(_repo, showHeader: true).Stdout);
        }
        finally
        {
            Out.UseTerminals(stdoutIsTerminal: false, stderrIsTerminal: false, noColor: null, term: null);
        }
    }

    [Fact]
    public void FromALinkedWorktree_ListsTheSameRepo()
    {
        var feat = AddWorktree("feat", "-b", "feat");
        using var session = OpenSession(_repo);

        var fromMain = List(_repo);
        var fromWorktree = List(feat);

        Assert.Equal($"{_repo}\tmain\trunning\n{feat}\tfeat\tidle\n", fromMain.Stdout);
        Assert.Equal(fromMain, fromWorktree);
    }

    [Fact]
    public void ARepoWithoutWorktrees_ListsOnlyTheMainCheckout()
    {
        var listing = List(_repo);
        Assert.Equal(new Listing(0, $"{_repo}\tmain\tidle\n", ""), listing);
    }

    [Fact]
    public void ControlCharactersInAnEntry_AreEscaped_SoTheyCantAddAFieldOrALine()
    {
        var feat = AddWorktree("feat", "-b", "feat");
        File.WriteAllText(Path.Combine(Entry("feat"), "HEAD"), "ref: refs/heads/a\tb\x1b[31m\n");
        var forged = Path.Combine(Common, "worktrees", "forged");
        Directory.CreateDirectory(forged);
        File.WriteAllText(Path.Combine(forged, "gitdir"), "/nowhere\tidle\n/x\x1b/.git\n");
        var tabbed = Path.Combine(Common, "worktrees", "tab");
        Directory.CreateDirectory(tabbed);
        File.WriteAllText(Path.Combine(tabbed, "gitdir"), $"{_t.Path}/x\ty/.git\n");
        File.WriteAllText(Path.Combine(tabbed, "HEAD"), "ref: refs/heads/main\r\n");

        var listing = List(_repo);

        Assert.Equal(
            $"{_repo}\tmain\tidle\n" +
            $"{feat}\ta\\tb\\x1b[31m\tidle\n" +
            // A gitdir file of more than one line isn't one Git wrote, so it isn't read as a path.
            $"{forged}\t(unknown)\tunreadable\n" +
            $"{_t.Path}/x\\ty\tmain\tprunable\n",
            listing.Stdout);
    }

    [Fact]
    public void LinksAreNotFollowed_ForAnEntry_ItsFiles_OrTheWorktreesDir()
    {
        var feat = AddWorktree("feat", "-b", "feat");
        var elsewhere = _t.Sub("elsewhere");
        File.WriteAllText(Path.Combine(elsewhere, "gitdir"), Path.Combine(feat, ".git") + "\n");
        File.WriteAllText(Path.Combine(elsewhere, "HEAD"), "ref: refs/heads/secret\n");
        File.CreateSymbolicLink(Entry("linked"), elsewhere);
        var files = Path.Combine(Common, "worktrees", "files");
        Directory.CreateDirectory(files);
        File.CreateSymbolicLink(Path.Combine(files, "gitdir"), Path.Combine(elsewhere, "gitdir"));
        File.CreateSymbolicLink(Path.Combine(files, "HEAD"), Path.Combine(elsewhere, "HEAD"));
        File.WriteAllText(Path.Combine(Common, "worktrees", "stray"), "not an entry\n");

        var listing = List(_repo);

        Assert.Equal(0, listing.ExitCode);
        Assert.Equal(
            $"{_repo}\tmain\tidle\n" +
            $"{feat}\tfeat\tidle\n" +
            $"{Entry("files")}\t(unknown)\tunreadable\n" +
            $"{Entry("linked")}\t(unknown)\tunreadable\n" +
            $"{Entry("stray")}\t(unknown)\tunreadable\n",
            listing.Stdout);
        Assert.DoesNotContain("secret", listing.Stdout);
    }

    [Fact]
    public void AWorktreesDirThatsALink_IsntListed_AndTheListFails()
    {
        var elsewhere = _t.Sub("elsewhere");
        Directory.CreateDirectory(Path.Combine(elsewhere, "x"));
        File.WriteAllText(Path.Combine(elsewhere, "x", "gitdir"), "/somewhere/.git\n");
        File.CreateSymbolicLink(Path.Combine(Common, "worktrees"), elsewhere);

        var listing = List(_repo);

        Assert.Equal(1, listing.ExitCode);
        Assert.Equal($"{_repo}\tmain\tidle\n", listing.Stdout);
        Assert.Equal($"pen: error: {Common}/worktrees isn't a directory pen can list, so only the main checkout is shown\n",
            listing.Stderr);
    }

    [Fact]
    public void AMissingGitdirOrHead_IsUnreadableOrUnknown()
    {
        var feat = AddWorktree("feat", "-b", "feat");
        var other = AddWorktree("other", "-b", "other");
        File.Delete(Path.Combine(Entry("feat"), "gitdir"));
        File.Delete(Path.Combine(Entry("other"), "HEAD"));

        var listing = List(_repo);

        Assert.Equal(
            $"{_repo}\tmain\tidle\n" +
            $"{other}\t(unknown)\tidle\n" +
            $"{Entry("feat")}\tfeat\tunreadable\n",
            listing.Stdout);
        Assert.True(Directory.Exists(feat));
    }

    [Fact]
    public void AtMostMaxEntriesAreRead_WithANote()
    {
        for (var i = 0; i <= WorktreeListing.MaxEntries; i++)
            Directory.CreateDirectory(Entry($"e{i:D4}"));

        var listing = List(_repo);

        Assert.Equal(0, listing.ExitCode);
        var lines = listing.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(WorktreeListing.MaxEntries + 1, lines.Length);
        Assert.Equal(
            $"pen: warning: {Common}/worktrees has more than {WorktreeListing.MaxEntries} entries: only that many were read\n",
            listing.Stderr);
    }

    [Fact]
    public void OutsideARepo_IsRefused()
    {
        var plain = _t.Sub("plain");
        var e = Assert.Throws<PenException>(() => List(plain));
        Assert.Equal($"{plain} isn't a git repo: run it in a repo's main checkout or one of its " +
            "worktrees", e.Message);
    }

    [Fact]
    public void AWorktreeOfABareRepo_IsRefused()
    {
        var bare = Path.Combine(_t.Path, "bare.git");
        Git.Run(_t.Path, "clone", "-q", "--bare", _repo, bare);
        var wt = Path.Combine(_t.Path, "bare-wt");
        Git.Run(bare, "worktree", "add", "-q", wt);

        var e = Assert.Throws<PenException>(() => List(wt));

        Assert.Equal($"this is a worktree of the bare repo {bare}, which pen doesn't support",
            e.Message);
    }

    [Theory]
    [InlineData("ref: refs/heads/main\n", "main")]
    [InlineData("ref: refs/heads/feature/x", "feature/x")]
    [InlineData("ref: refs/remotes/origin/main\n", "refs/remotes/origin/main")]
    [InlineData("0123456789abcdef0123456789abcdef01234567\n", "(detached)")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\n", "(detached)")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF01234567\n", "(unknown)")]
    [InlineData("0123456789abcdef\n", "(unknown)")]
    [InlineData("ref: \n", "(unknown)")]
    [InlineData("ref: refs/heads/\n", "(unknown)")]
    [InlineData("", "(unknown)")]
    [InlineData("\uFEFFref: refs/heads/main\n", "(unknown)")]
    public void ReadHead_NamesTheBranch_DetachedOrUnknown(string text, string expected)
    {
        var head = Path.Combine(_t.Path, "HEAD");
        File.WriteAllText(head, text, new UTF8Encoding(false));
        Assert.Equal(expected, WorktreeListing.ReadHead(head));
    }

    [Fact]
    public void ReadHead_OfANonUtf8OrOversizedOrMissingFile_IsUnknown()
    {
        var head = Path.Combine(_t.Path, "HEAD");
        File.WriteAllBytes(head, [.. "ref: refs/heads/"u8, 0xff]);
        Assert.Equal("(unknown)", WorktreeListing.ReadHead(head));
        File.WriteAllText(head, "ref: refs/heads/" + new string('x', 2 * 1024 * 1024));
        Assert.Equal("(unknown)", WorktreeListing.ReadHead(head));
        Assert.Equal("(unknown)", WorktreeListing.ReadHead(Path.Combine(_t.Path, "missing")));
        Assert.Equal("(unknown)", WorktreeListing.ReadHead(_t.Path));
    }
}
