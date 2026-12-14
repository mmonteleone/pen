namespace Pen.IntegrationTests;

/// <summary>
/// Host <c>git worktree add</c> into a folder of linked worktrees while a session without Docker-in-Docker runs there,
/// as a workspace script extends one: a worktree of a repo the session serves stays, live and at the session's end,
/// named directly or through a symlink in the directory of symlinks the session started with. One of a repo it doesn't
/// serve is moved aside: where the watcher sees host changes (Linux), as host git makes it, so the add fails and git
/// removes what it made; where it doesn't (Docker in a VM sharing a macOS file system), at the session's end, with a
/// warning.
/// </summary>
public sealed class HostWorktreeAddSessionTests(HostWorktreeAddSessionTests.Fixture fixture)
    : IClassFixture<HostWorktreeAddSessionTests.Fixture>
{
    [Fact(DisplayName = "a worktree host git adds of a served repo stays while the session runs")]
    public void TheAddedWorktreesStayLive() =>
        Assert.True(fixture.HostAdded && fixture.KeptLive, fixture.Session.Describe());

    [Fact(DisplayName = "...and after its end, with no warning naming it")]
    public void TheAddedWorktreesStayAtTheEnd()
    {
        Assert.True(fixture.KeptAtEnd, fixture.Session.Describe());
        IntegrationAssert.Lacks(fixture.Session, "r1b/.git");
        IntegrationAssert.Lacks(fixture.Session, "r2b/.git");
    }

    [Fact(DisplayName = "...so host git status works in it")]
    public void HostGitWorksInTheAddedWorktrees() =>
        Assert.True(fixture.StatusWorks, fixture.Session.Describe());

    [Fact(DisplayName = "one of a repo the session doesn't serve is moved aside, live or at the end with a warning")]
    public void AnUnservedReposWorktreeIsMoved()
    {
        Assert.True(fixture.UnservedMoved, fixture.Session.Describe());
        if (fixture.UnservedMovedAtEnd)
        {
            IntegrationAssert.ContainsGitWarning(fixture.Session);
            IntegrationAssert.Contains(fixture.Session, "r3b/.git → r3b/.git.pen-quarantine");
        }
    }

    /// <summary>Starts a session in a folder with worktrees of r1 (through a symlink, as a workspace script makes)
    /// and r2 (directly); while it runs, the host adds a second worktree of each the same way, and one of r3, which
    /// the folder had none of.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        /// <summary>How long the host waits after adding before it looks: well past the watcher's patience for a
        /// .git file whose entry isn't there yet, and its moving one aside.</summary>
        private static readonly TimeSpan Settle = TimeSpan.FromSeconds(4);

        private string _mains = "";

        private string _ws = "";

        private string _links = "";

        internal CommandResult Session { get; private set; } = null!;

        internal bool HostAdded { get; private set; }

        internal bool KeptLive { get; private set; }

        internal bool KeptAtEnd { get; private set; }

        internal bool StatusWorks { get; private set; }

        internal bool UnservedMoved { get; private set; }

        internal bool UnservedAddFailed { get; private set; }

        internal bool UnservedMovedAtEnd { get; private set; }

        protected override void Prepare()
        {
            _mains = CreateEmptyProject(".pen-integration-hwmain.").Dir;
            _ws = CreateEmptyProject(".pen-integration-hw.").Dir;
            _links = Path.Combine(CreateEmptyProject(".pen-integration-hwlinks.").Dir, "issue");
            Directory.CreateDirectory(_links);
            foreach (var repo in new[] { "r1", "r2", "r3" })
                IntegrationGit.CreateRepo(Path.Combine(_mains, repo), repo);
            Add("r1", "r1", linked: true);
            Add("r2", "r2", linked: false);
            var handshake = Path.Combine(_ws, "handshake");
            Directory.CreateDirectory(handshake);
            var agent = Track(Cli.WithWorkingDirectory(_ws).Start("run", "bash", "-c",
                "touch handshake/ready; for i in $(seq 1200); do [ -e handshake/host-done ] && exit 0; sleep 0.1; " +
                "done; exit 1"));
            if (Polling.WaitUntil(() => File.Exists(Path.Combine(handshake, "ready")) || agent.HasExited,
                TimeSpan.FromMinutes(3)) && !agent.HasExited)
            {
                var r1b = Add("r1", "r1b", linked: true);
                var r2b = Add("r2", "r2b", linked: false);
                // Where the watcher sees it at once, it moves the .git file before git worktree add is done with it.
                UnservedAddFailed = IntegrationGit.CreateCommand(Path.Combine(_mains, "r3"), "worktree", "add", "-q",
                    "--detach", Path.Combine(_ws, "r3b")).Run().ExitCode != 0;
                HostAdded = true;
                Thread.Sleep(Settle);
                KeptLive = Holds("r1b", r1b) && Holds("r2b", r2b);
            }
            File.WriteAllText(Path.Combine(handshake, "host-done"), "");
            Session = agent.WaitForExit();
            KeptAtEnd = HostAdded && File.Exists(GitFile("r1b")) && File.Exists(GitFile("r2b"));
            StatusWorks = KeptAtEnd
                && IntegrationGit.CreateCommand(Path.Combine(_ws, "r1b"), "status", "--porcelain").Run().ExitCode == 0
                && IntegrationGit.CreateCommand(Path.Combine(_ws, "r2b"), "status", "--porcelain").Run().ExitCode == 0;
            UnservedMovedAtEnd = HostAdded && !File.Exists(GitFile("r3b"))
                && File.Exists(Path.Combine(_ws, "r3b", ".git.pen-quarantine"));
            var r3b = Path.Combine(_ws, "r3b");
            UnservedMoved = UnservedMovedAtEnd || (HostAdded && !File.Exists(GitFile("r3b"))
                && (UnservedAddFailed || Directory.EnumerateFiles(r3b, ".git.pen-quarantine-*").Any()));
        }

        /// <summary>Adds the worktree <paramref name="name"/> of <paramref name="repo"/> to the folder, its .git file
        /// leading through a symlink in the directory of symlinks if <paramref name="linked"/>.</summary>
        /// <returns>What its .git file holds.</returns>
        private string Add(string repo, string name, bool linked)
        {
            var main = Path.Combine(_mains, repo);
            IntegrationGit.RunHostGit(main, "worktree", "add", "-q", "--detach", Path.Combine(_ws, name));
            if (linked)
            {
                var link = Path.Combine(_links, name);
                File.CreateSymbolicLink(link, Path.Combine(main, ".git", "worktrees", name));
                File.WriteAllText(GitFile(name), $"gitdir: {link}\n");
            }
            return File.ReadAllText(GitFile(name));
        }

        private string GitFile(string name) => Path.Combine(_ws, name, ".git");

        /// <summary>Whether the worktree <paramref name="name"/>'s .git file is there, holding
        /// <paramref name="content"/>.</summary>
        private bool Holds(string name, string content) =>
            File.Exists(GitFile(name)) && File.ReadAllText(GitFile(name)) == content;
    }
}
