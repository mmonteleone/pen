namespace Pen.Tests;

/// <summary>
/// pen completion query's sessions and worktrees, read from fixture state dirs and repos. Captures the console and
/// takes session locks: runs alone, with the other lock tests.
/// </summary>
[Collection(nameof(LockAndProcessTests))]
public sealed class CompletionQueryTests : IDisposable
{
    private const string Key = "pen-p-11111111";

    private readonly TempDir _t = new();
    private readonly HostEnv _host;

    public CompletionQueryTests() => _host = _t.Host();

    public void Dispose() => _t.Dispose();

    /// <summary>Runs the query for <paramref name="words"/>, which must exit 0 with nothing on stderr.</summary>
    private string Query(string? startDir, params string[] words) => QueryWith(() => _host, startDir, words);

    private static string QueryWith(Func<HostEnv> readHost, string? startDir, params string[] words)
    {
        var (stdout, stderr) = (Console.Out, Console.Error);
        var (output, errors) = (new StringWriter(), new StringWriter());
        Console.SetOut(output);
        Console.SetError(errors);
        try
        {
            var tree = new CommandTree(() => null, RecipeCatalog.Embedded);
            Assert.Equal(0, new CompletionQueryCommand(readHost, () => startDir, tree).Run(words));
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
        Assert.Equal("", errors.ToString());
        return output.ToString();
    }

    private SessionDir AddSession(string id, params string[] command)
    {
        var session = new SessionDir(Key, Path.Combine(_host.GetRuntimeDir(Key), "sessions", id));
        Directory.CreateDirectory(session.Path);
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={_host.Home}/src/p\n");
        session.WriteCommand(command);
        File.WriteAllText(session.AttachableMarker, "");
        File.WriteAllText(session.ComposeFile, "");
        return session;
    }

    [Fact]
    public void SessionsAreOffered_WithTheirProjectAndCommand_WhenPenAttachTakesThem()
    {
        AddSession("aaaa0001", "claude", "-p", "a\nb");
        AddSession("aaaa0002");
        File.Delete(AddSession("bbbb0001", "ended").ComposeFile);
        File.Delete(AddSession("bbbb0002", "older").AttachableMarker);
        File.WriteAllText(AddSession("bbbb0003", "ending").EndCheckRunningMarker, "");
        File.WriteAllText(AddSession("bbbb0004", "pending").EndCheckPendingMarker, "");

        Assert.Equal("none\naaaa0001\t~/src/p: claude -p 'a b'\naaaa0002\t~/src/p: (shell)\n",
            Query(null, "attach", "--session", ""));
        Assert.Equal("none\n--session=aaaa0002\t~/src/p: (shell)\n", Query(null, "attach", "--session=aaaa0002"));
        Assert.Equal("none\n", Query(null, "attach", "--session", "b"));
    }

    [Fact]
    public void ASessionsRecordsCantPutAnythingElseInTheAnswer()
    {
        AddSession("$(id)", "x");
        AddSession("-rf", "x");
        File.WriteAllText(AddSession("aaaa0001", "a\x1b[2J").EnvFile, "PROJECT_DIR=/p\tq\x1b[2J\n");

        Assert.Equal("none\naaaa0001\t/p\\tq\\x1b[2J: 'a\\x1b[2J'\n", Query(null, "attach", "--session", ""));
    }

    /// <summary>
    /// Asking whether a session runs takes its session.lock and its gate, so the query never does: it makes neither
    /// file, and offers a session whether or not they're held.
    /// </summary>
    [Fact]
    public void ASessionsLocksAreNeverTaken()
    {
        var free = AddSession("aaaa0001", "x");
        var held = AddSession("aaaa0002", "x");
        using var session = FileLock.TryTake(held.LockFile, exclusive: true);
        using var gate = FileLock.TryTake(held.AttachGateFile, exclusive: true);
        var before = ListTree();

        var answer = Query(null, "attach", "--session", "");

        Assert.Equal("none\naaaa0001\t~/src/p: x\naaaa0002\t~/src/p: x\n", answer);
        Assert.False(File.Exists(free.LockFile));
        Assert.False(File.Exists(free.AttachGateFile));
        Assert.Equal(before, ListTree());
    }

    [Fact]
    public void ASourceThatFailsOffersNothing()
    {
        Assert.Equal("none\n",
            QueryWith(() => throw new PenException("HOME isn't set"), null, "attach", "--session", ""));
        Assert.Equal("none\n", Query(null, "attach", "--session", "")); // no state dir

        var session = AddSession("aaaa0001", "x");
        File.Delete(session.CommandFile);
        Assert.Equal("none\naaaa0001\t~/src/p: ?\n", Query(null, "attach", "--session", ""));
        if (Environment.IsPrivilegedProcess)
            return;
        File.SetUnixFileMode(session.EnvFile, UnixFileMode.None);
        Assert.Equal("none\n", Query(null, "attach", "--session", ""));
    }

    private string AddWorktree(string repo, params string[] args)
    {
        Git.Run(repo, ["worktree", "add", "-q", .. args]);
        return Path.GetFullPath(args[^1], repo);
    }

    [Fact]
    public void LinkedWorktreesAreOffered_WithTheirBranches_NeverTheMainCheckout()
    {
        var repo = Git.Repo(_t.Sub("src", "pen"));
        var one = AddWorktree(repo, "-b", "fix/one", "../pen-one");
        AddWorktree(repo, "--detach", "../pen-two");
        AddWorktree(repo, "-b", "spaced", "../pen three");
        Directory.Delete(AddWorktree(repo, "-b", "gone", "../pen-gone"), recursive: true);
        AddWorktree(repo, "-b", "broken", "../pen-broken");
        File.WriteAllText(Path.Combine(repo, ".git", "worktrees", "pen-broken", "gitdir"), "");

        const string relative = "files\n../pen-one\tfix/one\n../pen-two\t(detached)\n";
        Assert.Equal(relative, Query(repo, "worktree", "remove", ""));
        Assert.Equal("files\n../pen-two\t(detached)\n", Query(repo, "worktree", "remove", "../pen-t"));
        Assert.Equal($"files\n{one}\tfix/one\n{_t.Path}/src/pen-two\t(detached)\n",
            Query(repo, "worktree", "rm", "/"));
        Assert.Equal("files\n", Query(repo, "worktree", "remove", "~"));
        Assert.Equal("files\n", Query(repo, "worktree", "add", ""));

        // From a linked worktree it's the same repo, and from a symlink to the repo, the paths are from its real one.
        Assert.Equal("files\n../pen-two\t(detached)\n", Query(one, "worktree", "remove", "../"));
        var link = Path.Combine(_t.Sub("links", "deeper"), "pen");
        File.CreateSymbolicLink(link, repo);
        Assert.Equal(relative, Query(link, "worktree", "remove", ""));
    }

    /// <summary>A docker session's agent can write .git/worktrees, so what it names there is only data.</summary>
    [Fact]
    public void AWorktreeEntryAnAgentWroteCantPutACommandOnTheLine()
    {
        var repo = Git.Repo(_t.Sub("src", "pen"));
        AddWorktree(repo, "-b", "real", "../pen-real");
        foreach (var (index, name) in new[] { "$(touch${IFS}PWNED)", "a;id", "a`id`", "a\tb", "-rf" }.Index())
        {
            var dir = _t.Sub("src", name == "-rf" ? "pen/-rf" : name);
            AddEntry(repo, $"e{index}", dir, "ref: refs/heads/\x1b[2J\n");
        }
        AddEntry(repo, "main", repo, "ref: refs/heads/x\n");
        AddEntry(repo, "same", Path.Combine(_t.Path, "src", "pen-real"), "ref: refs/heads/x\n");
        AddEntry(repo, "odd", _t.Sub("src", "pen-odd"), "ref: refs/heads/a\tb\x1b[2J\n");

        Assert.Equal("files\n../pen-odd\ta\\tb\\x1b[2J\n../pen-real\treal\n",
            Query(repo, "worktree", "remove", "").Replace("../pen-real\tx\n", "../pen-real\treal\n"));
    }

    private static void AddEntry(string repo, string name, string dir, string head)
    {
        var entry = Path.Combine(repo, ".git", "worktrees", name);
        Directory.CreateDirectory(entry);
        File.WriteAllText(Path.Combine(entry, "gitdir"), Path.Combine(dir, ".git") + "\n");
        File.WriteAllText(Path.Combine(entry, "HEAD"), head);
        File.WriteAllText(Path.Combine(entry, "commondir"), "../..\n");
        if (!Path.Exists(Path.Combine(dir, ".git")))
            File.WriteAllText(Path.Combine(dir, ".git"), $"gitdir: {entry}\n");
    }

    [Fact]
    public void OutsideARepo_OrWithTheDirGone_ThereAreOnlyFileNames()
    {
        Assert.Equal("files\n", Query(_t.Sub("plain"), "worktree", "remove", ""));
        Assert.Equal("files\n", Query(Path.Combine(_t.Path, "gone"), "worktree", "remove", ""));
        Assert.Equal("files\n", Query(null, "worktree", "remove", ""));

        var bare = _t.Sub("bare.git");
        Git.Run(bare, "init", "-q", "--bare");
        Git.Run(Git.Repo(_t.Sub("seed")), "push", "-q", bare, "main");
        Assert.Equal("files\n", Query(AddWorktree(bare, "-b", "x", "../wt"), "worktree", "remove", ""));
    }

    [Fact]
    public void TheQueryCreatesNothing_AndNeverReadsTheHostWhereItIsntNeeded()
    {
        var repo = Git.Repo(_t.Sub("repo"));
        var before = ListTree();

        foreach (var words in (string[][])[[""], ["attach", "--session", ""], ["worktree", "remove", ""], ["-"], []])
            Query(repo, words);

        Assert.Equal(before, ListTree());
        Assert.StartsWith("files\n", QueryWith(
            () => throw new InvalidOperationException("the host was read"), repo, "worktree", "remove", ""));
    }

    private string[] ListTree() =>
        [.. Directory.EnumerateFileSystemEntries(_t.Path, "*", SearchOption.AllDirectories).Order()];
}
