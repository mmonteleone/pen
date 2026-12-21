namespace Pen.Tests;

/// <summary>
/// The locks sessions, pen sign and pen clean take, for a project with two
/// dirs (its main checkout and a linked worktree sharing its key).
/// Takes locks: runs alone, with the other lock tests.
/// </summary>
[Collection(nameof(LockAndProcessTests))]
public sealed class SessionLockTests : IDisposable
{
    private const string Key = "pen-repo-00000000";
    private readonly TempDir _t = new();
    private readonly HostEnv _host;
    private readonly string _runtime;
    private readonly Project _main;
    private readonly Project _wt;

    public SessionLockTests()
    {
        _host = _t.Host();
        _runtime = _host.GetRuntimeDir(Key);
        Directory.CreateDirectory(_runtime);
        var mainDir = _t.Sub("repo");
        var wtDir = _t.Sub("repo-feat");
        var common = Path.Combine(mainDir, ".git");
        _main = new Project(mainDir, Key, common, mainDir);
        _wt = new Project(wtDir, Key, common, mainDir);
    }

    public void Dispose() => _t.Dispose();

    /// <summary>A session as pen ps sees it: open, PROJECT_DIR set, its session.lock held.</summary>
    private FileLock OpenSession(string id, Project p)
    {
        var s = new SessionDir(Key, Path.Combine(_runtime, "sessions", id));
        Directory.CreateDirectory(s.Path);
        File.WriteAllText(s.EnvFile, $"PROJECT_DIR={p.Dir}\nPEN_PROJECT={Key}\n");
        File.WriteAllText(s.ComposeFile, "");
        return FileLock.TryTake(s.LockFile, exclusive: true)!;
    }

    private static string Refused(Func<IDisposable> take) => Assert.Throws<PenException>(() => take().Dispose()).Text();

    [Fact]
    public void WorktreeLockIsPerDir()
    {
        Assert.NotEqual(SessionRegistry.GetWorktreeLockFile(_runtime, _main.Dir), SessionRegistry.GetWorktreeLockFile(_runtime, _wt.Dir));
        Assert.Equal(SessionRegistry.GetWorktreeLockFile(_runtime, _main.Dir), SessionRegistry.GetWorktreeLockFile(_runtime, _main.Dir));
        Assert.Equal(_runtime, Path.GetDirectoryName(SessionRegistry.GetWorktreeLockFile(_runtime, _wt.Dir)));
        Assert.Matches("^worktree-[0-9a-f]{8}\\.lock$", Path.GetFileName(SessionRegistry.GetWorktreeLockFile(_runtime, _wt.Dir)));
    }

    [Fact]
    public void SessionsShareBothLocks_EvenInTheSameDir()
    {
        using var a = SessionRegistry.TakeForSession(_runtime, _main);
        using var b = SessionRegistry.TakeForSession(_runtime, _main);
        using var c = SessionRegistry.TakeForSession(_runtime, _wt);
        Assert.Equal(2, a.Held.Count);
        Assert.Equal(
            [SessionRegistry.GetProjectLockFile(_runtime), SessionRegistry.GetWorktreeLockFile(_runtime, _main.Dir)],
            a.Held.Select(l => l.Path));
    }

    [Fact]
    public void SignRefusedWhileASessionRunsInItsDir_ListingOnlyThatDirsSessions()
    {
        using var lm = SessionRegistry.TakeForSession(_runtime, _main);
        using var lw = SessionRegistry.TakeForSession(_runtime, _wt);
        using var sm = OpenSession("aaaa0001", _main);
        using var sw = OpenSession("aaaa0002", _wt);

        var msg = Refused(() => SessionRegistry.TakeForSign(_host, _main));
        Assert.Contains("refusing to sign while a session is running in this directory:", msg);
        Assert.Contains($"  {Key}-aaaa0001-agent", msg);
        Assert.DoesNotContain("aaaa0002", msg);
    }

    [Fact]
    public void SignAllowedWhileOnlyAnotherWorktreeHasASession()
    {
        using var lw = SessionRegistry.TakeForSession(_runtime, _wt);
        using var sw = OpenSession("aaaa0002", _wt);
        using var sign = SessionRegistry.TakeForSign(_host, _main);
        Assert.Equal(2, sign.Held.Count);
    }

    [Fact]
    public void WhileSignRuns_SessionsInItsDirAreRefused_OthersStart()
    {
        using var sign = SessionRegistry.TakeForSign(_host, _main);

        Assert.Equal("pen: error: a pen sign is running in this directory, or pen worktree remove is removing it\n" +
            "  hint: try again once it's done", Refused(() => SessionRegistry.TakeForSession(_runtime, _main)));
        using (SessionRegistry.TakeForSession(_runtime, _wt)) { }

        Assert.Contains("another pen sign is running in this directory", Refused(() => SessionRegistry.TakeForSign(_host, _main)));
        using (SessionRegistry.TakeForSign(_host, _wt)) { }
        Assert.Contains("a pen sign, pen clean, pen home reset, or pen worktree add or remove is running", Refused(() => SessionRegistry.TakeForClean(_host, _main)));
    }

    [Fact]
    public void WorktreeRemoveRefusedWhileASessionRunsInIt_AndWhileItRuns_SessionsThereAreRefused_OthersStart()
    {
        using (SessionRegistry.TakeForSession(_runtime, _wt))
        using (OpenSession("aaaa0002", _wt))
        {
            var msg = Refused(() => SessionRegistry.TakeForWorktreeRemove(_host, _runtime, Key, _wt.Dir));
            Assert.Contains("refusing to remove the worktree while a session is running in it:", msg);
            Assert.Contains($"  {Key}-aaaa0002-agent", msg);
        }
        const string Held = "refusing to remove the worktree: a session is starting or running in it, or a session of " +
            "another project serves it, or a pen sign or another pen worktree remove is running in it\n" +
            "  hint: try again once it's done";
        using (SessionRegistry.TakeForSign(_host, _wt))
            Assert.Contains(Held, Refused(() => SessionRegistry.TakeForWorktreeRemove(_host, _runtime, Key, _wt.Dir)));
        // A session starting holds the lock shared before it's open.
        using (SessionRegistry.TakeForSession(_runtime, _wt))
            Assert.Contains(Held, Refused(() => SessionRegistry.TakeForWorktreeRemove(_host, _runtime, Key, _wt.Dir)));

        using var remove = SessionRegistry.TakeForWorktreeRemove(_host, _runtime, Key, _wt.Dir);
        Assert.Equal(2, remove.Held.Count);
        Assert.Contains("or pen worktree remove is removing it", Refused(() => SessionRegistry.TakeForSession(_runtime, _wt)));
        using (SessionRegistry.TakeForSession(_runtime, _main)) { }
        Assert.Contains("a pen sign, pen clean, pen home reset, or pen worktree add or remove is running", Refused(() => SessionRegistry.TakeForClean(_host, _main)));
    }

    [Fact]
    public void ARefusedSessionLeavesProjectLockFree()
    {
        using (SessionRegistry.TakeForSign(_host, _main))
            Assert.Throws<PenException>(() => SessionRegistry.TakeForSession(_runtime, _main));
        // Nothing left held by the refused take: clean gets project.lock exclusive.
        using var clean = SessionRegistry.TakeForClean(_host, _main);
    }

    [Fact]
    public void WhileCleanRuns_SessionsAndSignAreRefused()
    {
        using var clean = SessionRegistry.TakeForClean(_host, _main);
        Assert.Equal("pen: error: a pen clean or pen home reset is running in this project\n  hint: try again once it's done",
            Refused(() => SessionRegistry.TakeForSession(_runtime, _wt)));
        Assert.Contains("refusing to sign: a pen clean or pen home reset is running", Refused(() => SessionRegistry.TakeForSign(_host, _main)));
        // The refused sign released nothing it didn't take, and took nothing: the worktree lock is free.
        using var w = FileLock.TryTake(SessionRegistry.GetWorktreeLockFile(_runtime, _main.Dir), exclusive: true);
        Assert.NotNull(w);
    }

    [Fact]
    public void CleanRefusedWhileASessionRunsInAnyDir_ListingAll()
    {
        using var lm = SessionRegistry.TakeForSession(_runtime, _main);
        using var lw = SessionRegistry.TakeForSession(_runtime, _wt);
        using var sm = OpenSession("aaaa0001", _main);
        using var sw = OpenSession("aaaa0002", _wt);

        var msg = Refused(() => SessionRegistry.TakeForClean(_host, _wt));
        Assert.Contains("refusing to clean while 2 sessions are running in this project:", msg);
        Assert.Contains($"  {Key}-aaaa0001-agent", msg);
        Assert.Contains($"  {Key}-aaaa0002-agent", msg);
    }

    [Fact]
    public void RunningIn_FiltersByProjectDir()
    {
        using var sm = OpenSession("aaaa0001", _main);
        using var sw = OpenSession("aaaa0002", _wt);
        var dead = new SessionDir(Key, Path.Combine(_runtime, "sessions", "aaaa0003"));
        Directory.CreateDirectory(dead.Path);
        File.WriteAllText(dead.EnvFile, $"PROJECT_DIR={_main.Dir}\n");
        File.WriteAllText(dead.ComposeFile, "");

        Assert.Equal(["aaaa0001"], SessionRegistry.FindRunningIn(Key, _runtime, _main.Dir).Select(s => s.Id));
        Assert.Equal(["aaaa0002"], SessionRegistry.FindRunningIn(Key, _runtime, _wt.Dir).Select(s => s.Id));
        Assert.Empty(SessionRegistry.FindRunningIn(Key, _runtime, _t.Sub("elsewhere")));
        Assert.Equal(2, SessionRegistry.FindRunning(Key, _runtime).Count);
    }

    [Fact]
    public void AllowTargets_ThisDirsSessions_OrEveryProjectsWithGlobal()
    {
        using var sm = OpenSession("aaaa0001", _main);
        using var sw1 = OpenSession("aaaa0002", _wt);
        using var sw2 = OpenSession("aaaa0003", _wt);

        const string otherKey = "pen-other-11111111";
        var other = new SessionDir(otherKey, Path.Combine(_host.GetRuntimeDir(otherKey), "sessions", "bbbb0001"));
        Directory.CreateDirectory(other.Path);
        File.WriteAllText(other.EnvFile, $"PROJECT_DIR={_t.Sub("other")}\n");
        File.WriteAllText(other.ComposeFile, "");
        using var so = FileLock.TryTake(other.LockFile, exclusive: true)!;

        Assert.Equal(["aaaa0001"], new EgressTarget.InProject(_main).FindRunningSessions(_host).Select(s => s.Id));
        Assert.Equal(["aaaa0002", "aaaa0003"], new EgressTarget.InProject(_wt).FindRunningSessions(_host).Select(s => s.Id));
        Assert.Equal(["aaaa0001", "aaaa0002", "aaaa0003", "bbbb0001"],
            new EgressTarget.Global(_wt).FindRunningSessions(_host).Select(s => s.Id).Order(StringComparer.Ordinal));
        Assert.Equal(4, new EgressTarget.Global(null).FindRunningSessions(_host).Count);
    }

    /// <summary>
    /// An open session of another project, started in <paramref name="dir"/>, its session.lock held unless
    /// <paramref name="owned"/> is false (its Pen has exited).
    /// </summary>
    private FileLock? OpenElsewhere(string key, string id, string dir, bool docker = false, string? servedCommon = null,
        bool owned = true)
    {
        var s = new SessionDir(key, Path.Combine(_host.GetRuntimeDir(key), "sessions", id));
        Directory.CreateDirectory(s.Path);
        File.WriteAllText(s.EnvFile, $"PROJECT_DIR={dir}\nPEN_PROJECT={key}\n");
        if (docker)
            File.WriteAllText(s.DockerMarker, "");
        s.WriteTrustedRoots(servedCommon is null ? [] : [new PinnedDir(servedCommon, servedCommon, 1, 2, null)]);
        File.WriteAllText(s.ComposeFile, "");
        return owned ? FileLock.TryTake(s.LockFile, exclusive: true)! : null;
    }

    private const string ExitHint = "  hint: exit them first (or, for one you can't reach, docker rm -f <name>: its pen then ends the session)";

    /// <summary>
    /// pen sign refuses while a session is open in a folder of clones holding the repo, naming it and where it
    /// started, but not for one in a sibling folder whose name starts the same.
    /// </summary>
    [Fact]
    public void SignRefusedWhileASessionInAFolderHoldingTheRepoIsOpen()
    {
        var folder = _t.Sub("main");
        var dir = _t.Sub("main", "repo-01");
        var repo = new Project(dir, "pen-repo-01-22222222", Path.Combine(dir, ".git"), dir);
        using var sibling = OpenElsewhere("pen-main2-33333333", "cccc0001", _t.Sub("main2"));
        SessionRegistry.RefuseSignWhileRunning(_host, repo);

        using (OpenElsewhere("pen-main-11111111", "bbbb0001", folder))
        {
            Assert.Equal($"""
                pen: error: refusing to sign while a session hasn't ended in a directory holding this one:
                  pen-main-11111111-bbbb0001-agent in {folder}
                {ExitHint}
                """, Assert.Throws<PenException>(() => SessionRegistry.RefuseSignWhileRunning(_host, repo)).Text());
        }

        // Still open once its Pen has exited, it may still have its agent running: only its own project's commands
        // end it.
        Assert.Equal($"""
            pen: error: refusing to sign while a session hasn't ended in a directory holding this one:
              pen-main-11111111-bbbb0001-agent in {folder} (its pen has exited): run pen true in {folder} to end it
              hint: end them first, as each line says
            """, Assert.Throws<PenException>(() => SessionRegistry.RefuseSignWhileRunning(_host, repo)).Text());
    }

    /// <summary>
    /// In a folder of linked worktrees, pen sign refuses in a worktree inside it while its session runs, but not in
    /// the main checkout outside it, whose git dir that session serves: that's a session in another worktree.
    /// </summary>
    [Fact]
    public void SignRefusedInAWorktreeInsideAFolderOfWorktreesWhileItsSessionRuns_NotInTheMainCheckout()
    {
        var mainDir = _t.Sub("clones", "repo-01");
        var common = Path.Combine(mainDir, ".git");
        const string repoKey = "pen-repo-01-22222222";
        var main = new Project(mainDir, repoKey, common, mainDir);
        var worktree = new Project(_t.Sub("ws", "1", "repo-01"), repoKey, common, mainDir);
        using var session = OpenElsewhere("pen-1-44444444", "dddd0001", _t.Sub("ws", "1"), servedCommon: common);

        Assert.Contains("refusing to sign while a session hasn't ended in a directory holding this one:\n" +
            $"  pen-1-44444444-dddd0001-agent in {_t.Sub("ws", "1")}\n",
            Assert.Throws<PenException>(() => SessionRegistry.RefuseSignWhileRunning(_host, worktree)).Text());
        SessionRegistry.RefuseSignWhileRunning(_host, main);
    }

    /// <summary>
    /// pen clean refuses while a session of another project holding or serving the repo is open, though its Pen has
    /// exited and it holds none of the repo's locks: one in a folder of clones holding the repo, or in a folder of
    /// worktrees serving its common dir. It releases project.lock as it refuses, and cleans once they've ended.
    /// </summary>
    [Fact]
    public void CleanRefusedWhileASessionOfAnotherProjectServingTheRepoIsOpen_OnceItsPenHasExited()
    {
        var folder = _t.Sub("clones");
        var mainDir = _t.Sub("clones", "repo-01");
        var common = Path.Combine(mainDir, ".git");
        const string repoKey = "pen-repo-01-22222222";
        Directory.CreateDirectory(_host.GetRuntimeDir(repoKey));
        var main = new Project(mainDir, repoKey, common, mainDir);
        var worktree = new Project(_t.Sub("elsewhere", "repo-01-feat"), repoKey, common, mainDir);
        using var sibling = OpenElsewhere("pen-clones2-33333333", "cccc0001", _t.Sub("clones2"), owned: false);
        using (SessionRegistry.TakeForClean(_host, main)) { }

        _ = OpenElsewhere("pen-clones-11111111", "bbbb0001", folder, owned: false);
        var holding = $"""
            pen: error: refusing to clean while a session hasn't ended in another project that holds or serves this one:
              pen-clones-11111111-bbbb0001-agent in {folder} (its pen has exited): run pen true in {folder} to end it
              hint: end them first, as each line says
            """;
        Assert.Equal(holding, Refused(() => SessionRegistry.TakeForClean(_host, main)));
        // From a linked worktree outside the folder, by its main checkout.
        Assert.Equal(holding, Refused(() => SessionRegistry.TakeForClean(_host, worktree)));
        File.Delete(new SessionDir("pen-clones-11111111",
            Path.Combine(_host.GetRuntimeDir("pen-clones-11111111"), "sessions", "bbbb0001")).ComposeFile);
        // The refusals released project.lock.
        using (SessionRegistry.TakeForClean(_host, main)) { }

        _ = OpenElsewhere("pen-ws-44444444", "dddd0001", _t.Sub("ws"), servedCommon: common, owned: false);
        Assert.Contains($"  pen-ws-44444444-dddd0001-agent in {_t.Sub("ws")} (its pen has exited): " +
            $"run pen true in {_t.Sub("ws")} to end it\n", Refused(() => SessionRegistry.TakeForClean(_host, main)));
    }

    /// <summary>
    /// When something holds project.lock while a session of another project holding the repo is open, pen clean's
    /// refusal names that session, and, when its Pen has exited and so holds none of the repo's locks, says something
    /// else holds the project too. A session whose Pen runs usually holds the lock itself, so its refusal says no more.
    /// </summary>
    [Fact]
    public void CleanRefusedWhileProjectLockIsHeld_SaysSomethingElseHoldsIt_OnlyWhenNoSessionFoundIsOwned()
    {
        var folder = _t.Sub("clones");
        var mainDir = _t.Sub("clones", "repo-01");
        const string repoKey = "pen-repo-01-22222222";
        var runtimeDir = _host.GetRuntimeDir(repoKey);
        Directory.CreateDirectory(runtimeDir);
        var main = new Project(mainDir, repoKey, Path.Combine(mainDir, ".git"), mainDir);
        using var held = FileLock.TryTake(SessionRegistry.GetProjectLockFile(runtimeDir), exclusive: false)!;

        _ = OpenElsewhere("pen-clones-11111111", "bbbb0001", folder, owned: false);
        Assert.Equal($"""
            pen: error: refusing to clean while a session hasn't ended in another project that holds or serves this one:
              pen-clones-11111111-bbbb0001-agent in {folder} (its pen has exited): run pen true in {folder} to end it
              something else holds this project too: a pen sign, pen clean, pen home reset, or pen worktree add or remove is running in it, or a session of it, or of another project that serves it, is starting or ending
              hint: end them first, as each line says; then try again once the rest is done
            """, Refused(() => SessionRegistry.TakeForClean(_host, main)));
        File.Delete(new SessionDir("pen-clones-11111111",
            Path.Combine(_host.GetRuntimeDir("pen-clones-11111111"), "sessions", "bbbb0001")).ComposeFile);

        using (OpenElsewhere("pen-clones-11111111", "bbbb0002", folder))
        {
            Assert.Equal($"""
                pen: error: refusing to clean while a session hasn't ended in another project that holds or serves this one:
                  pen-clones-11111111-bbbb0002-agent in {folder}
                {ExitHint}
                """, Refused(() => SessionRegistry.TakeForClean(_host, main)));
        }
    }

    /// <summary>
    /// pen worktree add and remove refuse while a session of another project that checks .git in full serves the
    /// repo, which they can't pause: one in a folder of clones holding its main checkout, or in a folder of worktrees
    /// serving its common dir. Sessions without --docker, and the repo's own, which they pause, don't stop them.
    /// </summary>
    [Fact]
    public void WorktreeAdminRefusedWhileADockerSessionOfAnotherProjectServesTheRepo()
    {
        var mainDir = _t.Sub("clones", "repo-01");
        var common = Path.Combine(mainDir, ".git");
        var main = new Project(mainDir, Key, common, mainDir);
        const string Refusal = "refusing to add the worktree";
        using (OpenElsewhere("pen-clones-11111111", "bbbb0001", _t.Sub("clones")))
        using (OpenElsewhere("pen-1-44444444", "dddd0001", _t.Sub("ws", "1"), servedCommon: common))
        using (OpenSession("aaaa0001", main))
        {
            File.WriteAllText(Path.Combine(_runtime, "sessions", "aaaa0001", "docker"), "");
            SessionRegistry.RefuseWorktreeAdminWhileServed(_host, main, Refusal);
        }

        using (OpenElsewhere("pen-clones-11111111", "bbbb0002", _t.Sub("clones"), docker: true))
        using (OpenElsewhere("pen-1-44444444", "dddd0002", _t.Sub("ws", "1"), docker: true, servedCommon: common))
        {
            Assert.Equal($"""
                pen: error: refusing to add the worktree while 2 sessions haven't ended in another project that serves this repo:
                  pen-1-44444444-dddd0002-agent in {_t.Sub("ws", "1")}
                  pen-clones-11111111-bbbb0002-agent in {_t.Sub("clones")}
                {ExitHint}
                """, Assert.Throws<PenException>(() => SessionRegistry.RefuseWorktreeAdminWhileServed(_host, main, Refusal)).Text());
        }
    }

    /// <summary>Pins <paramref name="dir"/> as a session's trusted-roots record does.</summary>
    private static PinnedDir Pin(string dir)
    {
        var status = Native.Stat(dir, follow: false)!.Value;
        return new(dir, dir, status.Device, status.Inode, status.BirthTime);
    }

    /// <summary>
    /// An open session of another project started in <paramref name="dir"/>, which it pinned as its project dir, its
    /// session.lock held.
    /// </summary>
    private FileLock OpenPinned(string key, string id, string dir, bool docker = false)
    {
        var s = new SessionDir(key, Path.Combine(_host.GetRuntimeDir(key), "sessions", id));
        Directory.CreateDirectory(s.Path);
        File.WriteAllText(s.EnvFile, $"PROJECT_DIR={dir}\nPEN_PROJECT={key}\n");
        if (docker)
            File.WriteAllText(s.DockerMarker, "");
        s.WriteTrustedRoots([Pin(dir)]);
        File.WriteAllText(s.ComposeFile, "");
        return FileLock.TryTake(s.LockFile, exclusive: true)!;
    }

    /// <summary>
    /// A session whose project folder was renamed while it ran still holds the repos in it, by the folder it pinned:
    /// pen sign and pen worktree add or remove there refuse, and so does a start in one whose check is pending, worded
    /// as a folder holding it. A session that pinned nothing is matched by path alone, and a pinned sibling folder
    /// whose name starts the same holds nothing.
    /// </summary>
    [Fact]
    public void ASessionWhoseFolderWasRenamed_StillHoldsTheReposInIt_ByThePinnedFolder()
    {
        var old = _t.Sub("old");
        var oldRepo = Git.Repo(_t.Sub("old", "repo-01"));
        using var sibling = OpenPinned("pen-old2-33333333", "cccc0001", _t.Sub("old2"), docker: true);
        using var unpinned = OpenElsewhere("pen-other-55555555", "eeee0001", old);
        using var session = OpenPinned("pen-old-11111111", "bbbb0001", old, docker: true);
        var moved = Path.Combine(_t.Path, "new");
        Directory.Move(old, moved);
        var repo = Project.Resolve(Path.Combine(moved, "repo-01"), _host);
        Assert.NotEqual(oldRepo, repo.Dir);

        Assert.Equal($"""
            pen: error: refusing to sign while a session hasn't ended in a directory holding this one:
              pen-old-11111111-bbbb0001-agent in {old}
            {ExitHint}
            """, Assert.Throws<PenException>(() => SessionRegistry.RefuseSignWhileRunning(_host, repo)).Text());
        Assert.Contains("pen-old-11111111-bbbb0001-agent in", Assert.Throws<PenException>(() =>
            SessionRegistry.RefuseWorktreeAdminWhileServed(_host, repo, "refusing to add the worktree")).Text());

        MarkTreeCheck("pen-old-11111111", "bbbb0001", "tree-check-pending");
        MarkTreeCheck("pen-old2-33333333", "cccc0001", "tree-check-pending");
        MarkTreeCheck("pen-other-55555555", "eeee0001", "tree-check-pending");
        Assert.Equal(["bbbb0001"],
            SessionRegistry.FindEndCheckOverlapping(_host, repo.Key, repo.Dir).Select(s => s.Id));
        Assert.Contains($"session bbbb0001 in {old} (holds this project)",
            Assert.Throws<PenException>(() => DockerRunner(repo).Run(new(["true"]))).Text());
    }

    /// <summary>
    /// A session no pen owns or attaches to is named by what its end left, with how to end it: one whose Pen has
    /// exited by pen true in its folder, or, once that's renamed (it's found by the folder it pinned), by pen clean
    /// --stale, which removes its containers before its files; one whose check is pending by pen true there, or by
    /// deleting its files where it's gone; and one kept for its copies by dealing with them, then deleting its files.
    /// </summary>
    [Theory]
    [InlineData("exited", false)]
    [InlineData("exited", true)]
    [InlineData("pending", false)]
    [InlineData("pending", true)]
    [InlineData("kept", false)]
    [InlineData("kept", true)]
    public void ASessionWhosePenHasExited_GetsTheWayOutForWhatItsEndLeft(string state, bool renamed)
    {
        var old = _t.Sub("old");
        Git.Repo(_t.Sub("old", "repo-01"));
        const string key = "pen-old-11111111";
        var session = new SessionDir(key, Path.Combine(_host.GetRuntimeDir(key), "sessions", "bbbb0001"));
        Directory.CreateDirectory(session.Path);
        File.WriteAllText(session.EnvFile, $"PROJECT_DIR={old}\nPEN_PROJECT={key}\n");
        session.WriteTrustedRoots([Pin(old)]);
        if (state == "pending")
            File.WriteAllText(session.EndCheckPendingMarker, "");
        if (state == "kept")
            session.WriteKeptForCopies([old]);
        File.WriteAllText(session.ComposeFile, "");
        var dir = old;
        if (renamed)
        {
            dir = Path.Combine(_t.Path, "new");
            Directory.Move(old, dir);
        }
        var repo = Project.Resolve(Path.Combine(dir, "repo-01"), _host);

        var refusal = Assert.Throws<PenException>(() => SessionRegistry.RefuseSignWhileRunning(_host, repo)).Text();

        var rm = $"end the session with rm -r {Shell.Quote(session.Path)}";
        var line = (state, renamed) switch
        {
            ("exited", false) => $"(its pen has exited): run pen true in {old} to end it",
            ("exited", true) => $"(its pen has exited): {old} isn't there any more, so no pen command there ends it: " +
                "pen clean --stale lists how to",
            ("pending", false) => $"(its end check couldn't finish): run pen true in {old} to check it again",
            ("pending", true) => $"(its end check couldn't finish): {old} isn't there any more, so no pen command " +
                $"checks it again: if the project was moved, inspect its .git and any repos nested in it by hand, " +
                $"then {rm}",
            _ => $"(kept open for the copies of its protected files): compare the copies in " +
                $"{Shell.Quote(session.ProtectedDir)} (manifest.json lists them) with what's on disk, put back by " +
                $"hand any you want to keep, then {rm}",
        };
        Assert.Contains($"  pen-old-11111111-bbbb0001-agent in {old} {line}\n", refusal);
        Assert.EndsWith("  hint: end them first, as each line says", refusal);
        if (state == "exited")
            Assert.DoesNotContain("rm -r", refusal);

        using var running = OpenElsewhere("pen-top-55555555", "eeee0001", _t.Path);
        Assert.EndsWith("  hint: end them first: exit those still running, and end each of the others as its line says",
            Assert.Throws<PenException>(() => SessionRegistry.RefuseSignWhileRunning(_host, repo)).Text());
    }

    /// <summary>
    /// A session that serves a clone nested in its project holds the clone's locks as a session started there would,
    /// until its end has finished: pen sign and pen clean there refuse while it runs, naming it and where it started,
    /// and it doesn't start while either runs, leaving nothing held or made.
    /// </summary>
    [Fact]
    public void ASessionServingANestedClone_HoldsItsLocks_ToItsEnd()
    {
        using var repos = TempDir.OutsideContainerDirs();
        var folder = Project.Resolve(repos.Sub("clones"), _host);
        var clone = Project.Resolve(Git.Repo(repos.Sub("clones", "c1")), _host);
        ProjectRuntime.EnsureRuntimeDir(_host, clone);

        // The served repos' locks are taken once the image is built, which needs docker.
        using (new FakeDocker(_t, "exit 0\n"))
        {
            using (SessionRegistry.TakeForSign(_host, clone))
            {
                Assert.Equal($"""
                    pen: error: not starting: a pen sign is running in {clone.Dir}, which this session would serve, or pen worktree remove is removing it
                      hint: try again once it's done
                    """, Assert.Throws<PenException>(() => DockerRunner(folder).Run(new(["true"]))).Text());
            }
            using (SessionRegistry.TakeForClean(_host, clone))
            {
                Assert.Equal($"""
                    pen: error: not starting: a pen clean or pen home reset is running in the repo of {clone.Dir}, which this session would serve
                      hint: try again once it's done
                    """, Assert.Throws<PenException>(() => DockerRunner(folder).Run(new(["true"]))).Text());
            }
        }
        var sessions = Path.Combine(_host.GetRuntimeDir(folder.Key), "sessions");
        Assert.Empty(Directory.GetDirectories(sessions));
        using (SessionRegistry.TakeForClean(_host, folder)) { }

        WhileASessionRuns(folder, docker: false, _ =>
        {
            var agent = $"{SessionRegistry.FindOpen(folder.Key, _host.GetRuntimeDir(folder.Key)).Single().Container} " +
                $"in {folder.Dir}";
            var sign = Refused(() => SessionRegistry.TakeForSign(_host, clone));
            Assert.Contains("refusing to sign while a session hasn't ended in a directory holding this one:", sign);
            Assert.Contains(agent, sign);
            var clean = Refused(() => SessionRegistry.TakeForClean(_host, clone));
            Assert.Contains("refusing to clean while a session hasn't ended in another project that holds or serves " +
                "this one:", clean);
            Assert.Contains(agent, clean);
        });

        using (SessionRegistry.TakeForSign(_host, clone)) { }
        using (SessionRegistry.TakeForClean(_host, clone)) { }
    }

    /// <summary>
    /// A session in a folder of linked worktrees holds each worktree's locks under its repo's project: pen worktree
    /// remove of it and pen sign in it refuse while the session runs, naming it, and the session doesn't start while pen
    /// worktree remove holds it. The repo's main checkout, which the session doesn't serve, isn't held.
    /// </summary>
    [Fact]
    public void ASessionInAFolderOfWorktrees_HoldsEachWorktreesLocks_ToItsEnd()
    {
        using var repos = TempDir.OutsideContainerDirs();
        var main = Git.Repo(repos.Sub("clones", "r"));
        var ws = repos.Sub("ws");
        Git.Run(main, "worktree", "add", "-q", "-b", "w1", Path.Combine(ws, "w1"));
        var folder = Project.Resolve(ws, _host);
        var worktree = Project.Resolve(Path.Combine(ws, "w1"), _host);
        var repo = Project.Resolve(main, _host);
        Assert.Equal(repo.Key, worktree.Key);
        ProjectRuntime.EnsureRuntimeDir(_host, repo);
        var runtime = _host.GetRuntimeDir(repo.Key);

        // The served repos' locks are taken once the image is built, which needs docker.
        using (new FakeDocker(_t, "exit 0\n"))
        using (SessionRegistry.TakeForWorktreeRemove(_host, runtime, repo.Key, worktree.Dir))
        {
            Assert.Contains($"not starting: a pen sign is running in {worktree.Dir}, which this session would serve, or " +
                "pen worktree remove is removing it",
                Assert.Throws<PenException>(() => DockerRunner(folder).Run(new(["true"]))).Text());
        }

        WhileASessionRuns(folder, docker: false, _ =>
        {
            var agent = $"{SessionRegistry.FindOpen(folder.Key, _host.GetRuntimeDir(folder.Key)).Single().Container} " +
                $"in {folder.Dir}";
            var remove = Refused(() => SessionRegistry.TakeForWorktreeRemove(_host, runtime, repo.Key, worktree.Dir));
            Assert.Contains("refusing to remove the worktree while a session hasn't ended in a directory holding it:",
                remove);
            Assert.Contains(agent, remove);
            var sign = Refused(() => SessionRegistry.TakeForSign(_host, worktree));
            Assert.Contains("refusing to sign while a session hasn't ended in a directory holding this one:", sign);
            Assert.Contains(agent, sign);
            using (SessionRegistry.TakeForSign(_host, repo)) { }
        });

        using (SessionRegistry.TakeForWorktreeRemove(_host, runtime, repo.Key, worktree.Dir)) { }
    }

    /// <summary>
    /// Writes <paramref name="marker"/> (tree-check-pending or tree-check-running) in the session of
    /// <paramref name="key"/> with <paramref name="id"/>.
    /// </summary>
    private void MarkTreeCheck(string key, string id, string marker) =>
        File.WriteAllText(Path.Combine(_host.GetRuntimeDir(key), "sessions", id, marker), "");

    /// <summary>
    /// A start refuses while a session of another project, started in a folder holding this one or inside it, hasn't
    /// finished checking its working tree (pending, or still running in its own Pen), naming each and where it
    /// started, by project key; and whether its own Pen still runs makes no difference, since this Pen can't end it.
    /// </summary>
    [Theory]
    [InlineData("tree-check-pending", true)]
    [InlineData("tree-check-running", false)]
    public void ARunRefuses_WhileASessionInAFolderHoldingTheProject_OrInsideIt_HasntFinishedCheckingIt(
        string marker, bool owned)
    {
        var holding = _t.Path;
        var inside = _t.Sub("repo", "sub");
        using var holder = OpenElsewhere("pen-ws-11111111", "bbbb0001", holding, owned: owned);
        MarkTreeCheck("pen-ws-11111111", "bbbb0001", marker);

        Assert.Equal($"""
            pen: error: not starting: pen hasn't finished checking a directory that holds this project or is inside it for repos its session's sandbox made:
              session bbbb0001 in {holding} (holds this project)
              hint: run pen true in {holding} to check it again (it says what it can't check), then run pen again
            """, Assert.Throws<PenException>(() => DockerRunner(_main).Run(new(["true"]))).Text());

        using var nested = OpenElsewhere("pen-sub-22222222", "cccc0001", inside, owned: owned);
        MarkTreeCheck("pen-sub-22222222", "cccc0001", marker);

        Assert.Equal($"""
            pen: error: not starting: pen hasn't finished checking 2 directories that hold this project or are inside it for repos their sessions' sandboxes made:
              session cccc0001 in {inside} (inside this project)
              session bbbb0001 in {holding} (holds this project)
              hint: run pen true in each to check it again (it says what it can't check), then run pen again
            """, Assert.Throws<PenException>(() => DockerRunner(_main).Run(new(["true"]))).Text());
    }

    /// <summary>
    /// A start refuses while a session of another project (another key) started in this project's own directory hasn't
    /// finished checking its working tree, as the one that holds this project or is inside it does.
    /// </summary>
    [Fact]
    public void ARunRefuses_WhileASessionOfAnotherProjectInThisProjectsDirectory_HasntFinishedCheckingIt()
    {
        using var same = OpenElsewhere("pen-same-44444444", "eeee0001", _main.Dir);
        MarkTreeCheck("pen-same-44444444", "eeee0001", "tree-check-running");

        Assert.Equal($"""
            pen: error: not starting: pen hasn't finished checking a directory that holds this project or is inside it for repos its session's sandbox made:
              session eeee0001 in {_main.Dir} (this project's directory)
              hint: run pen true in {_main.Dir} to check it again (it says what it can't check), then run pen again
            """, Assert.Throws<PenException>(() => DockerRunner(_main).Run(new(["true"]))).Text());
    }

    /// <summary>
    /// A start refuses while a docker session of another project, started in a folder holding this one, hasn't
    /// finished its check of Git, worded as a check for git files as well as repos.
    /// </summary>
    [Fact]
    public void ARunRefuses_WhileADockerSessionInAFolderHoldingTheProject_HasntFinishedItsCheck()
    {
        var holding = _t.Path;
        using var holder = OpenElsewhere("pen-ws-11111111", "bbbb0001", holding, docker: true);
        MarkTreeCheck("pen-ws-11111111", "bbbb0001", "tree-check-pending");

        Assert.Equal($"""
            pen: error: not starting: pen hasn't finished checking a directory that holds this project or is inside it for git files and repos its session's sandbox made:
              session bbbb0001 in {holding} (holds this project)
              hint: run pen true in {holding} to check it again (it says what it can't check), then run pen again
            """, Assert.Throws<PenException>(() => DockerRunner(_main).Run(new(["true"]))).Text());
    }

    /// <summary>
    /// A start refusing for a pending session of another project whose directory isn't there any more says how to end
    /// it, since no pen command can check it again; one still running its check gets no such line.
    /// </summary>
    [Fact]
    public void ARunRefusingForAPendingSessionWhoseDirectoryIsGone_SaysHowToEndIt()
    {
        var gone = Path.Combine(_t.Path, "repo", "gone");
        using var pending = OpenElsewhere("pen-gone-55555555", "ffff0001", gone);
        MarkTreeCheck("pen-gone-55555555", "ffff0001", "tree-check-pending");
        var path = Path.Combine(_host.GetRuntimeDir("pen-gone-55555555"), "sessions", "ffff0001");

        Assert.Equal($"""
            pen: error: not starting: pen hasn't finished checking a directory that holds this project or is inside it for repos its session's sandbox made:
              session ffff0001 in {gone} (inside this project)
                {gone} isn't there any more, so no pen command checks it again: if the project was moved, inspect its .git and any repos nested in it by hand, then end the session with rm -r {Shell.Quote(path)}
              hint: end each session as its line above says, then run pen again
            """, Assert.Throws<PenException>(() => DockerRunner(_main).Run(new(["true"]))).Text());

        using var running = OpenElsewhere("pen-sub-22222222", "cccc0001", _t.Sub("repo", "sub"));
        MarkTreeCheck("pen-sub-22222222", "cccc0001", "tree-check-running");

        var text = Assert.Throws<PenException>(() => DockerRunner(_main).Run(new(["true"]))).Text();
        Assert.Contains("rm -r", text);
        Assert.Contains("or end the sessions whose directories are gone as their lines above say", text);
    }

    /// <summary>
    /// Only other projects' open sessions started in a folder holding the project or inside it, whose check of the
    /// working tree hasn't finished, count: not one in a sibling folder, or one whose name only starts with the
    /// project's, or one whose check is over, or the project's own, which its recovery and start check instead.
    /// </summary>
    [Fact]
    public void FindTreeCheckOverlapping_FindsOnlyOtherProjectsUnsettledSessionsInOrAroundTheProject()
    {
        using var sibling = OpenElsewhere("pen-other-11111111", "bbbb0001", _t.Sub("other"));
        MarkTreeCheck("pen-other-11111111", "bbbb0001", "tree-check-pending");
        using var prefix = OpenElsewhere("pen-repo2-22222222", "cccc0001", _t.Sub("repo2"));
        MarkTreeCheck("pen-repo2-22222222", "cccc0001", "tree-check-running");
        using var settled = OpenElsewhere("pen-ws-33333333", "dddd0001", _t.Path);
        using var own = OpenSession("aaaa0001", _main);
        MarkTreeCheck(Key, "aaaa0001", "tree-check-pending");

        Assert.Empty(SessionRegistry.FindEndCheckOverlapping(_host, Key, _main.Dir));

        MarkTreeCheck("pen-ws-33333333", "dddd0001", "tree-check-running");

        Assert.Equal(["dddd0001"], SessionRegistry.FindEndCheckOverlapping(_host, Key, _main.Dir).Select(s => s.Id));
    }

    /// <summary>
    /// Only other projects' open sessions started in a folder holding the project, or in the project's dir itself,
    /// enclose it: not one inside it, or in a folder whose name only starts with the project's, or the project's own,
    /// or one that has ended.
    /// </summary>
    [Fact]
    public void FindEnclosing_FindsOnlyOtherProjectsOpenSessionsAtOrHoldingTheProject()
    {
        Assert.Empty(SessionRegistry.FindEnclosing(_host, Key, _main.Dir));

        using var inside = OpenElsewhere("pen-sub-11111111", "bbbb0001", _t.Sub("repo", "sub"));
        using var prefix = OpenElsewhere("pen-re-33333333", "dddd0001", Path.Combine(_t.Path, "re"));
        using var own = OpenSession("aaaa0001", new Project(_t.Path, Key, _main.CommonGitDir, _main.RepoDir));
        OpenElsewhere("pen-ended-44444444", "ffff0001", _t.Path, owned: false);
        File.Delete(new SessionDir("pen-ended-44444444",
            Path.Combine(_host.GetRuntimeDir("pen-ended-44444444"), "sessions", "ffff0001")).ComposeFile);

        Assert.Empty(SessionRegistry.FindEnclosing(_host, Key, _main.Dir));

        using var same = OpenElsewhere("pen-same-22222222", "cccc0001", _main.Dir);
        using var outer = OpenElsewhere("pen-ws-55555555", "eeee0001", _t.Path);

        Assert.Equal(["cccc0001", "eeee0001"],
            SessionRegistry.FindEnclosing(_host, Key, _main.Dir).Select(s => s.Id));
    }

    /// <summary>
    /// A session whose folder was renamed while it ran still encloses the projects in it, by the folder it pinned,
    /// whether its Pen runs or has exited.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FindEnclosing_FindsASessionWhoseFolderWasRenamed_ByThePinnedFolder(bool owned)
    {
        var old = _t.Sub("old");
        Git.Repo(_t.Sub("old", "repo-01"));
        using var session = OpenPinned("pen-old-11111111", "bbbb0001", old);
        if (!owned)
            session.Dispose();
        var moved = Path.Combine(_t.Path, "new");
        Directory.Move(old, moved);
        var repo = Project.Resolve(Path.Combine(moved, "repo-01"), _host);

        Assert.Equal(["bbbb0001"], SessionRegistry.FindEnclosing(_host, repo.Key, repo.Dir).Select(s => s.Id));
    }

    /// <summary>
    /// A session whose env or trusted-roots file is gone by the time it's read (here, left as a dangling symlink,
    /// which File.Exists counts) doesn't enclose the project, and doesn't fail the look.
    /// </summary>
    [Theory]
    [InlineData("env")]
    [InlineData("trusted-roots")]
    public void FindEnclosing_SkipsASessionWhoseRecordsGoWhileItReads(string record)
    {
        using var gone = OpenElsewhere("pen-ws-55555555", "eeee0001", Path.Combine(_t.Path, "elsewhere"));
        var s = new SessionDir("pen-ws-55555555",
            Path.Combine(_host.GetRuntimeDir("pen-ws-55555555"), "sessions", "eeee0001"));
        var file = record == "env" ? s.EnvFile : s.TrustedRootsFile;
        File.Delete(file);
        File.CreateSymbolicLink(file, Path.Combine(_t.Path, "missing", "file"));
        using var outer = OpenElsewhere("pen-out-66666666", "aaaa0001", _t.Path);

        Assert.Equal(["aaaa0001"], SessionRegistry.FindEnclosing(_host, Key, _main.Dir).Select(s => s.Id));
    }

    /// <summary>
    /// Runs a --docker session in <paramref name="first"/> whose compose run waits, calls
    /// <paramref name="whileRunning"/> with the number of docker calls so far, then lets the first end normally.
    /// </summary>
    private void WhileADockerSessionRuns(Project first, Action<int> whileRunning) =>
        WhileASessionRuns(first, docker: true, whileRunning);

    /// <summary>
    /// Runs a session in <paramref name="first"/>, a --docker one if <paramref name="docker"/>, as
    /// <see cref="WhileADockerSessionRuns"/> does.
    /// </summary>
    private void WhileASessionRuns(Project first, bool docker, Action<int> whileRunning)
    {
        var running = Path.Combine(_t.Path, "first-running");
        var release = Path.Combine(_t.Path, "release-first");
        // Only the first compose run waits, so a second session that isn't refused fails the test at once.
        using var fake = new FakeDocker(_t, $$"""
            case " $* " in *" compose "*" run "*)
              if mkdir '{{running}}' 2>/dev/null; then
                i=0; while [ ! -e '{{release}}' ] && [ $i -lt 600 ]; do sleep 0.05; i=$((i+1)); done
              fi ;;
            esac
            exit 0

            """);
        var firstExit = -1;
        var thread = new Thread(() =>
            firstExit = DockerRunner(first).Run(new(["true"]) { DockerSource = docker ? DockerSource.Flag : null }));
        thread.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => Directory.Exists(running), TimeSpan.FromSeconds(30)), "the first session never ran");
            whileRunning(File.ReadAllLines(Path.Combine(_t.Path, "calls")).Length);
        }
        finally
        {
            File.WriteAllText(release, "");
            thread.Join();
        }
        Assert.Equal(0, firstExit);
        Assert.Empty(SessionRegistry.FindOpen(first.Key, _host.GetRuntimeDir(first.Key)));
    }

    private SessionRunner DockerRunner(Project project) =>
        new(new ProjectContext(_host, project, UserConfiguration.Empty, ProjectConfiguration.Empty),
            new Answers(new StringReader(""), IsTerminal: false), RecipeCatalog.Embedded, TimeProvider.System);

    private string[] CallsSince(int count) => [.. File.ReadAllLines(Path.Combine(_t.Path, "calls")).Skip(count)];

    [Fact]
    public void DindLockIsPerDir()
    {
        Assert.NotEqual(SessionRegistry.GetDindLockFile(_runtime, _main.Dir), SessionRegistry.GetDindLockFile(_runtime, _wt.Dir));
        Assert.Equal(_runtime, Path.GetDirectoryName(SessionRegistry.GetDindLockFile(_runtime, _main.Dir)));
        Assert.Equal($"dind-{Project.HashPath(_main.Dir)}.lock", Path.GetFileName(SessionRegistry.GetDindLockFile(_runtime, _main.Dir)));
        Assert.Equal($"dind-{Project.HashPath(_wt.Dir)}.lock", Path.GetFileName(SessionRegistry.GetDindLockFile(_runtime, _wt.Dir)));
    }

    /// <summary>
    /// A second docker session in the same dir is refused, naming what gave it Docker and pointing at pen attach,
    /// before it publishes anything or creates a volume, while the first is running and holds the dir's dind lock; the
    /// first then ends normally.
    /// </summary>
    [Theory]
    [InlineData(false, "--docker")]
    [InlineData(true, "docker = true in .pen/config.toml")]
    public void ASecondDockerSessionInTheSameDirIsRefusedWhileTheFirstHoldsTheDindLock(bool fromConfig, string named)
    {
        var source = fromConfig ? DockerSource.ProjectConfig : DockerSource.Flag;
        var project = Project.Resolve(Git.Repo(_t.Sub("docker-repo")), _host);
        var sessions = Path.Combine(_host.GetRuntimeDir(project.Key), "sessions");

        WhileADockerSessionRuns(project, callsBefore =>
        {
            var error = Assert.Throws<PenException>(() =>
                DockerRunner(project).Run(new(["true"]) { DockerSource = source }));

            Assert.Equal($"""
                pen: error: another Docker session is running in this directory, and only one can run in each at a time (this session gets Docker from {named})
                  hint: run pen attach to open a shell in the running one, or start this session in a linked worktree (pen worktree add)
                """, error.Text());
            Assert.Single(Directory.GetDirectories(sessions));
            Assert.DoesNotContain(CallsSince(callsBefore),
                call => call.StartsWith("volume ", StringComparison.Ordinal) || call.StartsWith("compose ", StringComparison.Ordinal));
        });
    }

    /// <summary>
    /// In a dir that isn't a Git repo, where pen worktree add refuses, the refusal of a second docker session points
    /// only at pen attach.
    /// </summary>
    [Fact]
    public void ASecondDockerSessionInAPlainDirIsRefusedWithoutTheWorktreeHint()
    {
        var project = Project.Resolve(_t.Sub("docker-plain"), _host);
        Assert.False(project.IsRepo);

        WhileADockerSessionRuns(project, _ =>
        {
            var error = Assert.Throws<PenException>(() =>
                DockerRunner(project).Run(new(["true"]) { DockerSource = DockerSource.Flag }));

            Assert.Equal("""
                pen: error: another Docker session is running in this directory, and only one can run in each at a time (this session gets Docker from --docker)
                  hint: run pen attach to open a shell in the running one
                """, error.Text());
        });
    }

    /// <summary>
    /// A docker session whose Pen dies (after this start's recovery saw it running) while a shell is attached to it
    /// keeps its dind, so the dind lock is free but the volume is in use: the start is refused, naming the session,
    /// instead of being told to remove the dind as one left over.
    /// </summary>
    [Fact]
    public void ADindStillUsedByASessionWithAttachedShellsIsRefusedByName()
    {
        var project = Project.Resolve(Git.Repo(_t.Sub("docker-repo")), _host);
        ProjectRuntime.EnsureRuntimeDir(_host, project);
        var runtime = _host.GetRuntimeDir(project.Key);
        var attached = new SessionDir(project.Key, Path.Combine(runtime, "sessions", "aaaa0001"));
        Directory.CreateDirectory(attached.ProtectedDir);
        File.WriteAllText(attached.ProtectedManifest, ProtectedFiles.Serialize(new([], [])));
        File.WriteAllText(attached.EnvFile, $"PROJECT_DIR={project.Dir}\nPEN_PROJECT={project.Key}\n");
        File.WriteAllText(attached.StartedWithGit, project.CommonGitDir + "\n");
        File.WriteAllText(attached.ModulesFile, "");
        File.WriteAllText(attached.DockerMarker, "");
        File.WriteAllText(attached.AttachGateFile, "");
        File.WriteAllText(attached.ComposeFile, "");
        var owner = FileLock.TryTake(attached.LockFile, exclusive: true);
        using var gate = FileLock.TryTakeExisting(attached.AttachGateFile, exclusive: false, out _);
        var dying = Path.Combine(_t.Path, "owner-dying");
        var died = Path.Combine(_t.Path, "owner-died");
        // The first docker call comes after recovery: the owner dies there.
        using var docker = new FakeDocker(_t, $$"""
            if [ ! -e '{{died}}' ]; then
              : > '{{dying}}'
              i=0; while [ ! -e '{{died}}' ] && [ $i -lt 600 ]; do sleep 0.05; i=$((i+1)); done
            fi
            case "$*" in "ps -a --filter volume="*) echo '{{attached.DindContainer}}' ;; esac
            exit 0

            """);
        Exception? error = null;
        var start = new Thread(() =>
            error = Record.Exception(() => DockerRunner(project).Run(new(["true"]) { DockerSource = DockerSource.Flag })));
        start.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => File.Exists(dying), TimeSpan.FromSeconds(30)), "docker was never called");
            owner?.Dispose();
        }
        finally
        {
            File.WriteAllText(died, "");
            start.Join();
        }

        Assert.Equal("""
            pen: error: a session with attached shells still uses this directory's Docker (session aaaa0001)
              hint: exit its attached shells, then try again
            """, Assert.IsType<PenException>(error).Text());
        Assert.Equal(["aaaa0001"], Directory.GetDirectories(Path.Combine(runtime, "sessions")).Select(Path.GetFileName));
        Assert.DoesNotContain(CallsSince(0), call => call.StartsWith("volume ", StringComparison.Ordinal));
    }

    /// <summary>
    /// A --docker session in a linked worktree runs while one in the main checkout holds its own dind lock: the
    /// worktree's session checks and creates the worktree's own volume, &lt;key&gt;_dind-&lt;hash of its dir&gt;.
    /// </summary>
    [Fact]
    public void ADockerSessionInAWorktreeRunsWhileTheMainCheckoutsRuns()
    {
        // On Linux, outside /tmp, where pen refuses to serve the common dir.
        using var repos = TempDir.OutsideContainerDirs();
        var repo = Git.Repo(repos.Sub("docker-repo"));
        Git.Run(repo, "worktree", "add", "-q", Path.Combine(repos.Path, "docker-wt"));
        var main = Project.Resolve(repo, _host);
        var worktree = Project.Resolve(Path.Combine(repos.Path, "docker-wt"), _host);
        Assert.Equal(main.Key, worktree.Key);
        var volume = $"{main.Key}_dind-{Project.HashPath(worktree.Dir)}";

        WhileADockerSessionRuns(main, callsBefore =>
        {
            Assert.Equal(0, DockerRunner(worktree).Run(new(["true"]) { DockerSource = DockerSource.Flag }));

            var calls = CallsSince(callsBefore);
            Assert.Contains($"ps -a --filter volume={volume} --format {{{{.Names}}}}", calls);
            Assert.Equal([$"volume create {volume}"], calls.Where(call => call.StartsWith("volume ", StringComparison.Ordinal)));
            using var mainDindLock = FileLock.TryTake(SessionRegistry.GetDindLockFile(_host.GetRuntimeDir(main.Key), main.Dir), exclusive: true);
            Assert.Null(mainDindLock);
        });
    }
}
