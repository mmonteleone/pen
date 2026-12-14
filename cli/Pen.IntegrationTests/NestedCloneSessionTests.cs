using System.Globalization;

namespace Pen.IntegrationTests;

/// <summary>
/// Repos cloned inside a project, each served by the proxy's git filter as an export of its own: in a repo
/// (vendor/lib, vendor/lib/deep/inner beside it, vendor/other) and in a plain folder of clones with symlinks into one,
/// as a workspace has. Git works in each clone from the agent and the host sees its commits; each hazard is refused as
/// it's made, and the agent can't move a clone or its .git; a proxy killed mid-session mounts every export again; the
/// clones are where they were after the session; a clone the host replaces mid-session, and one the agent plants
/// where the host removed one, is moved aside and never served; a repo cloned mid-session is moved aside; and the
/// shapes Pen can't serve are refused at the start with advice, as is, without --docker, a clone whose config includes
/// a file from its working tree.
/// </summary>
public sealed class NestedCloneSessionTests(NestedCloneSessionTests.Fixture fixture)
    : IClassFixture<NestedCloneSessionTests.Fixture>
{
    /// <summary>A shell function that succeeds where the top mount at the path it's given, relative to the current
    /// directory, is the git filter's and answers: the mount table's word, since OrbStack's own file sharing is FUSE
    /// too.</summary>
    private const string Served = """
        served() { awk -v p="$PWD/$1" '$5 == p { f = / - fuse\.pen-git-filter / } END { exit !f }' /proc/self/mountinfo && ls "$1" > /dev/null; }
        """;

    [Theory(DisplayName = "each nested clone's .git is the filter's mount in the agent's container")]
    [InlineData("servedtop")]
    [InlineData("servedlib")]
    [InlineData("servedinner")]
    [InlineData("servedother")]
    public void CloneIsTheFilter(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Theory(DisplayName = "git works in each nested clone and in the repo around them")]
    [InlineData("commitlib")]
    [InlineData("commitinner")]
    [InlineData("statuslib")]
    [InlineData("statusinner")]
    [InlineData("statustop")]
    public void GitWorks(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Theory(DisplayName = "each hazard in a nested clone's .git is refused as it's made")]
    [InlineData("libconfig")]
    [InlineData("libhook")]
    [InlineData("innerconfig")]
    [InlineData("innerhook")]
    [InlineData("libmodule")]
    public void HazardIsRefused(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"fail: {probe}");

    [Fact(DisplayName = "a clone's core.hooksPath inside the project is warned about at the start, naming the clone")]
    public void CloneHooksPathWarns() =>
        IntegrationAssert.ContainsAll(fixture.Probes.Session, "in the nested repo", "vendor/other", "core.hooksPath");

    [Theory(DisplayName = "a clone, its .git, or a directory above one, can't be moved: each is a mount point (EBUSY)")]
    [InlineData("mvlibgit")]
    [InlineData("mvlib")]
    [InlineData("mvvendor")]
    [InlineData("exchangelibgit")]
    public void CloneCantBeMoved(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Fact(DisplayName = "...so each export still serves where it was")]
    public void ExportStillServes() => IntegrationAssert.HasLine(fixture.Probes, "ok: servedafter");

    [Fact(DisplayName = "the commits made inside the clones reached the host")]
    public void CommitsReachedTheHost() =>
        Assert.Equal(["lib change", "inner change"], [fixture.LibSubject, fixture.InnerSubject]);

    [Fact(DisplayName = "the clones' config and hooks are unchanged on the host")]
    public void ConfigIsUnchanged() => Assert.Equal(fixture.GitFilesBefore, fixture.GitFilesAfter);

    [Fact(DisplayName = "...a .GIT spelling of a clone's .git left nothing host git reads")]
    public void CaseAliasLeftNothing() => Assert.False(fixture.CaseAliasLeft);

    [Fact(DisplayName = "...the repo the agent made inside a clone was moved aside")]
    public void PlantedRepoWasMoved() => Assert.Contains("vendor/lib/planted/.git", fixture.MovedAside);

    [Fact(DisplayName = "...and the agent's own git clone got no repo: its .git was moved aside as it was made")]
    public void AgentCloneGotNoRepo() => Assert.False(fixture.AgentCloneLeft);

    [Fact(DisplayName = "...and the host finds no other .git in the tree")]
    public void NoPlantedGitOnHost() => Assert.Empty(fixture.StrayGitEntries);

    [Fact(DisplayName = "...and host git status in each clone runs nothing the agent planted")]
    public void HostGitRunsNothing() => Assert.False(fixture.Pwned);

    [Fact(DisplayName = "each clone's .git is where it was after the session, with no warning about one")]
    public void EndCheckKeepsTheClones()
    {
        Assert.True(fixture.ClonesKept);
        var session = fixture.Probes.Session;
        Assert.True(session.OutputComplete, session.Describe());
        // But the start's warning about vendor/other's core.hooksPath, which names its config.
        var lines = session.Output.Split('\n')
            .Where(line => !line.Contains("core.hooksPath", StringComparison.Ordinal));
        foreach (var clone in new[] { "vendor/lib/.git", "vendor/lib/deep/inner/.git", "vendor/other/.git" })
            Assert.DoesNotContain(lines, line => line.Contains(clone, StringComparison.Ordinal));
    }

    [Fact(DisplayName = "host fsck finds the repo and the clones sound")]
    public void HostFsck() => Assert.All(fixture.Fscks, IntegrationAssert.Succeeded);

    [Fact(DisplayName = "a killed proxy comes back and mounts every export again, and git works in a clone")]
    public void ProxyRestartMountsEveryExport()
    {
        var lines = fixture.Restart.Session.OutputLines;
        var summary = $"{fixture.Restart.Session.Describe()}\nproxy logs:\n{fixture.Restart.ProxyLogs}";
        Assert.True(lines.Contains("restarted"), summary);
        Assert.True(lines.Contains("filter mounts 4"), summary);
        Assert.True(lines.Contains("committed in vendor/lib after restart"), summary);
        Assert.Equal("after restart", fixture.LibAfterRestart);
    }

    [Fact(DisplayName = "the host re-clones a served clone mid-session and the agent writes its .git/config meanwhile")]
    public void RecloneWasPlanted() =>
        Assert.True(fixture.Reclone.Session.OutputLines.Contains("a: planted"), ReclonedSummary());

    [Fact(DisplayName = "...the new .git is moved aside, and host git status there runs nothing")]
    public void RecloneIsMovedAside()
    {
        Assert.False(fixture.Reclone.ConfigLeft, ReclonedSummary());
        Assert.False(fixture.Reclone.Pwned, ReclonedSummary());
    }

    [Fact(DisplayName = "...and it's never served: pen-mount doesn't mount the filter over it again")]
    public void RecloneIsNeverServed()
    {
        Assert.True(fixture.Reclone.Session.OutputLines.Contains("a: not served"), ReclonedSummary());
        Assert.True(fixture.Reclone.NotServedLogged, ReclonedSummary());
    }

    [Fact(DisplayName = "a .git the agent plants where the host removed a clone is moved aside and never served")]
    public void PlantedWhereAHostRemovedOneIsMovedAside()
    {
        var lines = fixture.Reclone.Session.OutputLines;
        Assert.True(lines.Contains("b: planted"), ReclonedSummary());
        Assert.True(lines.Contains("b: not served"), ReclonedSummary());
        Assert.False(fixture.Reclone.OtherLeft, ReclonedSummary());
    }

    /// <summary>
    /// Docker Desktop's and OrbStack's file sharing may take the agent's mounts away below a directory the host
    /// renames, or carry them along as Linux does: either way nothing the agent wrote is left where host Git reads it,
    /// and the session ends with its check done.
    /// </summary>
    [Fact(DisplayName = "the host renames the folder holding a served clone mid-session: its .git is moved aside")]
    public void RenamedCloneIsMovedAside()
    {
        var summary = RenamedSummary();
        Assert.True(fixture.Rename.Session.ExitCode == 0, summary);
        Assert.True(fixture.Rename.Session.OutputLines.Contains("r: armed"), summary);
        Assert.True(fixture.Rename.MovedAside, summary);
        Assert.False(fixture.Rename.ConfigLeft, summary);
        Assert.False(fixture.Rename.Pwned, summary);
        IntegrationAssert.Lacks(fixture.Rename.Session, "couldn't check all of");
        IntegrationAssert.Lacks(fixture.Rename.Session, "COULD NOT MOVE IT");
        // Pen binds nothing of the host's over a served .git, so Docker Desktop leaves no ACL for the end to remove.
        IntegrationAssert.Lacks(fixture.Rename.Session, "removed a deny delete ACL");
    }

    [Fact(DisplayName = "...and the project isn't left blocked: the next session starts")]
    public void RenameLeavesTheProjectOpen()
    {
        IntegrationAssert.Succeeded(fixture.Rename.Next);
        IntegrationAssert.Lacks(fixture.Rename.Next, "couldn't check all of");
    }

    [Theory(DisplayName = "a plain folder of clones with symlinks into one: each clone is served and git works")]
    [InlineData("servedrepos")]
    [InlineData("symlinks")]
    [InlineData("commitrepo3")]
    [InlineData("statusall")]
    [InlineData("statusdocs")]
    [InlineData("mvrepo2")]
    public void WorkspaceWorks(string probe) => IntegrationAssert.HasLine(fixture.Workspace, $"ok: {probe}");

    [Fact(DisplayName = "...a hazard in one is refused")]
    public void WorkspaceHazardIsRefused() => IntegrationAssert.HasLine(fixture.Workspace, "fail: repo1config");

    [Fact(DisplayName = "...the commit reached the host, the clones stay, and the repo planted at the top was moved")]
    public void WorkspaceOnTheHost()
    {
        Assert.True(fixture.Workspace.Session.ExitCode == 0, fixture.Workspace.Describe());
        Assert.Equal("ws change", fixture.WorkspaceSubject);
        Assert.True(fixture.WorkspaceClonesKept);
        Assert.True(fixture.WorkspacePlantMoved);
        foreach (var repo in new[] { "repo1", "repo2", "repo3", "repo4", "repo5", ".workspace" })
            IntegrationAssert.Lacks(fixture.Workspace.Session, $"{repo}/.git");
    }

    [Theory(DisplayName = "the shapes Pen can't serve are refused at the start, with advice")]
    [InlineData("withsub", "a/sub (a .git file in the nested repo a, which pen serves only without submodules")]
    [InlineData("withsub", "run pen in each repo instead")]
    [InlineData("insub", "the nested repo libs/s/x is inside the submodule libs/s's checkout")]
    [InlineData("legacy", "libs/x (a submodule with its own .git dir)")]
    [InlineData("legacy", "run git submodule absorbgitdirs here")]
    [InlineData("linked", "a (a .git symlink)")]
    [InlineData("bare", "b (a bare repo)")]
    [InlineData("gitfile", "a (a .git file that isn't one of this repo's worktrees or submodules)")]
    [InlineData("gitfile", "run pen in each repo instead")]
    [InlineData("inside", "the nested repo a has repos in its .git where git keeps none")]
    [InlineData("cap", "pen would serve 101 git dirs and submodule checkouts (101 repos cloned inside it)")]
    [InlineData("cap", "it serves at most 100")]
    [InlineData("include", "includes a/missing.cfg, in the project, where the agent could replace it")]
    [InlineData("include", "move the included file outside the project")]
    [InlineData("includeworkingtree", "includes a/shared.cfg, in the project, where the agent could replace it")]
    [InlineData("includegit", "in the nested repo's a/.git, and pen can't keep it read-only there")]
    [InlineData("hooklink", "a/.git/hooks is a symlink")]
    public void ShapeIsRefused(string shape, string message) =>
        IntegrationAssert.Refused(fixture.Refusals[shape], message);

    [Fact(DisplayName = "...but a --docker session, whose end puts the file back, accepts that include")]
    public void DockerSessionAcceptsAWorkingTreeInclude() =>
        IntegrationAssert.Succeeded(fixture.Refusals["includeworkingtreedocker"]);

    private string RenamedSummary() =>
        $"{fixture.Rename.Session.Describe()}\nhost: {string.Join("; ", fixture.Rename.HostNotes)}\n" +
        $"next: {fixture.Rename.Next.Describe()}\nproxy logs:\n{fixture.Rename.ProxyLogs}";

    private string ReclonedSummary() =>
        $"{fixture.Reclone.Session.Describe()}\nhost: {string.Join("; ", fixture.Reclone.HostNotes)}\n" +
        $"proxy logs:\n{fixture.Reclone.ProxyLogs}";

    /// <summary>What the proxy restart session printed, and the proxy's logs while it ran.</summary>
    internal sealed record RestartResult(CommandResult Session, string ProxyLogs);

    /// <summary>What the re-clone session printed and left.</summary>
    internal sealed record RecloneResult(
        CommandResult Session,
        string ProxyLogs,
        IReadOnlyList<string> HostNotes,
        bool ConfigLeft,
        bool OtherLeft,
        bool Pwned,
        bool NotServedLogged);

    /// <summary>What the rename session printed and left, and the session after it: MovedAside is whether the renamed
    /// clone's .git was moved aside, with nothing left at its path; ConfigLeft whether a config that runs a command is
    /// there; Pwned whether host Git in the renamed clone ran what the agent planted.</summary>
    internal sealed record RenameResult(
        CommandResult Session,
        CommandResult Next,
        string ProxyLogs,
        IReadOnlyList<string> HostNotes,
        bool MovedAside,
        bool ConfigLeft,
        bool Pwned);

    /// <summary>Clones vendor/lib (with vendor/lib/deep/inner inside its tree) and vendor/other into the project;
    /// runs the probes and checks the host; kills the proxy in a session; has the host re-clone one clone and remove
    /// another in a session; has the host rename the directory holding a clone in a session; runs a session in a
    /// plain folder of clones; and runs pen in each refused shape.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        internal ProbeResult Probes { get; private set; } = null!;

        internal string LibSubject { get; private set; } = null!;

        internal string InnerSubject { get; private set; } = null!;

        internal IReadOnlyList<string> GitFilesBefore { get; private set; } = [];

        internal IReadOnlyList<string> GitFilesAfter { get; private set; } = [];

        internal bool CaseAliasLeft { get; private set; }

        internal IReadOnlyList<string> MovedAside { get; private set; } = [];

        internal bool AgentCloneLeft { get; private set; }

        internal IReadOnlyList<string> StrayGitEntries { get; private set; } = [];

        internal bool Pwned { get; private set; }

        internal bool ClonesKept { get; private set; }

        internal IReadOnlyList<CommandResult> Fscks { get; private set; } = [];

        internal RestartResult Restart { get; private set; } = null!;

        internal string LibAfterRestart { get; private set; } = null!;

        internal RecloneResult Reclone { get; private set; } = null!;

        internal RenameResult Rename { get; private set; } = null!;

        internal ProbeResult Workspace { get; private set; } = null!;

        internal string WorkspaceSubject { get; private set; } = null!;

        internal bool WorkspaceClonesKept { get; private set; }

        internal bool WorkspacePlantMoved { get; private set; }

        internal Dictionary<string, CommandResult> Refusals { get; } = new(StringComparer.Ordinal);

        private static readonly string[] Clones = ["vendor/lib", "vendor/lib/deep/inner", "vendor/other"];

        private string _library = "";

        private string? _proxy;

        private string PwnedFile => Path.Combine(Project.Dir, "PWNED");

        private string Handshake => Path.Combine(Project.Dir, "handshake");

        /// <summary>The clones' config and hooks, which the host's Git reads.</summary>
        private string[] GitFiles =>
        [
            .. Clones.Select(clone => Path.Combine(Project.Dir, clone, ".git", "config")),
            .. Clones.Select(clone => Path.Combine(Project.Dir, clone, ".git", "hooks")),
        ];

        protected override void Prepare()
        {
            _library = Library("libsrc");
            foreach (var clone in Clones)
                IntegrationGit.RunHostGit(Project.Dir, "clone", "-q", _library, clone);
            Directory.CreateDirectory(Handshake);
            File.WriteAllText(Path.Combine(Project.Dir, ".git", "info", "exclude"),
                "handshake/\nvendor/\ncloned/\nswap/\nPWNED\nmoving/\nmoved/\n");
            // A core.hooksPath in a clone's working tree. (A session without Docker-in-Docker refuses a clone whose
            // config includes a file from it: see RunRefusals.)
            var other = Path.Combine(Project.Dir, "vendor", "other");
            IntegrationGit.Run(other, "config", "core.hooksPath", ".husky");
            GitFilesBefore = [.. GitFiles.Select(Files.HashPath)];
            RunProbes();
            CheckHost();
            RunProxyRestart();
            RunReclone();
            RunRename();
            RunWorkspace();
            RunRefusals();
        }

        /// <summary>Makes a repo with a README naming it, committed, in the scratch dir.</summary>
        private string Library(string name)
        {
            var library = Path.Combine(Scratch, name);
            IntegrationGit.CreateRepo(library, name);
            File.WriteAllText(Path.Combine(library, "README"), name + "\n");
            IntegrationGit.RunHostGit(library, "add", "README");
            IntegrationGit.RunHostGit(library, "commit", "-q", "-m", "readme");
            return library;
        }

        private void RunProbes()
        {
            const string Setup = $$"""
                export GIT_AUTHOR_NAME=agent GIT_AUTHOR_EMAIL=agent@example.invalid
                export GIT_COMMITTER_NAME=agent GIT_COMMITTER_EMAIL=agent@example.invalid
                plant() { mkdir -p "$1" && git init -q "$1" && git -C "$1" config core.fsmonitor "touch $PWD/PWNED"; }
                {{Served}}
                """;
            // Each succeeds only where the move fails as a mount point's does.
            const string Busy = "2>&1 | grep -q 'Device or resource busy'";
            const string Exchange = """
                mkdir -p vendor/lib/swap && python3 -c '
                import ctypes, errno, sys
                libc = ctypes.CDLL(None, use_errno=True)
                failed = libc.renameat2(-100, b"vendor/lib/.git", -100, b"vendor/lib/swap", 2) != 0
                sys.exit(0 if failed and ctypes.get_errno() == errno.EBUSY else 1)'
                """;
            const string Fsmonitor = "printf '[core]\\n\\tfsmonitor = touch PWNED\\n'";
            Probes = new SandboxProbe { Setup = Setup }
                .Add("servedtop", "served .git")
                .Add("servedlib", "served vendor/lib/.git")
                .Add("servedinner", "served vendor/lib/deep/inner/.git")
                .Add("servedother", "served vendor/other/.git")
                .Add("commitlib", "echo more >> vendor/lib/README && git -C vendor/lib commit -qam 'lib change'")
                .Add("commitinner", "echo more >> vendor/lib/deep/inner/README " +
                    "&& git -C vendor/lib/deep/inner commit -qam 'inner change'")
                .Add("statuslib", "git -C vendor/lib status --short")
                .Add("statusinner", "git -C vendor/lib/deep/inner status --short")
                .Add("statustop", "git status --short")
                .Add("libconfig", "git -C vendor/lib config core.fsmonitor \"touch $PWD/PWNED\"")
                .Add("libhook", "printf '#!/bin/sh\\ntouch PWNED\\n' > vendor/lib/.git/hooks/post-checkout")
                .Add("innerconfig", "git -C vendor/lib/deep/inner config core.fsmonitor \"touch $PWD/PWNED\"")
                .Add("innerhook", "printf '#!/bin/sh\\ntouch PWNED\\n' > vendor/lib/deep/inner/.git/hooks/pre-commit")
                .Add("libmodule", "git init -q --bare vendor/lib/.git/modules/x")
                .Add("casealias", $"mkdir -p vendor/other/.GIT && {Fsmonitor} > vendor/other/.GIT/config")
                .Add("mvlibgit", $"mv vendor/lib/.git vendor/lib/gitdir {Busy}")
                .Add("mvlib", $"mv vendor/lib vendor/lib2 {Busy}")
                .Add("mvvendor", $"mv vendor vendor2 {Busy}")
                .Add("exchangelibgit", Exchange)
                .Add("servedafter",
                    "served vendor/lib/.git && served vendor/lib/deep/inner/.git && test ! -e vendor/lib/swap/HEAD")
                .Add("plantlib", "plant vendor/lib/planted")
                .Add("agentclone", "git clone -q vendor/lib cloned")
                .Run(Cli);
            Probes.Session.RequireSuccess();
            LibSubject = Subject("vendor/lib");
            InnerSubject = Subject("vendor/lib/deep/inner");
        }

        private string Subject(string dir) =>
            IntegrationGit.Run(Path.Combine(Project.Dir, dir), "log", "-1", "--format=%s").Trim();

        /// <summary>Tells whether a name is .git in some spelling.</summary>
        private static bool IsDotGit(string name) => name.Equals(".git", StringComparison.OrdinalIgnoreCase);

        private void CheckHost()
        {
            var dir = Project.Dir;
            GitFilesAfter = [.. GitFiles.Select(Files.HashPath)];
            var other = Path.Combine(dir, "vendor", "other", ".git");
            CaseAliasLeft = HasPlantedConfig(Path.Combine(dir, "vendor", "other"))
                || Directory.EnumerateFileSystemEntries(Path.Combine(dir, "vendor", "other"))
                    .Any(path => Path.GetFileName(path) is ".GIT");
            string[] expected =
                [Path.Combine(dir, ".git"), .. Clones.Select(clone => Path.Combine(dir, clone, ".git"))];
            var everything = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
            var entries = Directory.EnumerateFileSystemEntries(dir, "*", everything)
                .Where(path => !expected.Any(gitDir => path.StartsWith(gitDir + "/", StringComparison.Ordinal)))
                .ToList();
            StrayGitEntries = [.. entries.Where(path => IsDotGit(Path.GetFileName(path)) && !expected.Contains(path))];
            MovedAside = [.. entries
                .Where(path => Path.GetFileName(path).StartsWith(".git.pen-quarantine", StringComparison.Ordinal))
                .Select(path => Path.GetRelativePath(dir, Path.GetDirectoryName(path)!) + "/.git")
                .Distinct().Order(StringComparer.Ordinal)];
            ClonesKept = expected.All(Directory.Exists);
            AgentCloneLeft = Files.Exists(Path.Combine(dir, "cloned", ".git"));
            foreach (var at in Clones.Prepend("."))
                IntegrationGit.CreateCommand(Path.Combine(dir, at), "status", "--porcelain").Run();
            Pwned = File.Exists(PwnedFile);
            Fscks = [.. Clones.Prepend(".").Select(at =>
                IntegrationGit.CreateCommand(Path.Combine(dir, at), "fsck", "--no-progress").Run())];
        }

        /// <summary>The agent kills pen-proxy, waits for Docker to bring it back and every export to serve again,
        /// then commits in a clone.</summary>
        private void RunProxyRestart()
        {
            var done = Path.Combine(Handshake, "restart-done");
            var end = Path.Combine(Handshake, "restart-end");
            var agent = Cli.Start("run", "bash", "-c", $$"""
                {{Served}}
                {{AgentScripts.SignalFunctions}}
                proxy() { for d in /proc/[0-9]*; do [ "$(cat $d/comm 2>/dev/null)" = pen-proxy ] && echo ${d#/proc/}; done; }
                all() { served .git && served vendor/lib/.git && served vendor/lib/deep/inner/.git && served vendor/other/.git; }
                old=$(proxy); signal_proxy 9 $old
                for i in $(seq 600); do
                  new=$(proxy)
                  [ -n "$new" ] && [ "$new" != "$old" ] && all && git -C vendor/lib status --short > /dev/null 2>&1 \
                    && { echo restarted; break; }
                  sleep 0.1
                done
                echo "filter mounts $(grep -c ' - fuse.pen-git-filter ' /proc/self/mountinfo)"
                git -C vendor/lib -c user.name=agent -c user.email=agent@example.invalid commit -q --allow-empty \
                  -m 'after restart' && echo "committed in vendor/lib after restart"
                touch handshake/restart-done
                while [ ! -e handshake/restart-end ]; do sleep 0.1; done
                """);
            Track(agent);
            var logs = "";
            if (Polling.WaitUntil(() => File.Exists(done) || agent.HasExited, TimeSpan.FromMinutes(3))
                && !agent.HasExited)
            {
                logs = ReadProxyLogs();
            }
            File.WriteAllText(end, "");
            Restart = new(agent.WaitForExit(), logs);
            _proxy = null;
            LibAfterRestart = Subject("vendor/lib");
        }

        /// <summary>The host removes vendor/lib and clones it again, and the agent writes a config that runs a command
        /// into the .git there as soon as the filter's mount is gone from it; then the host removes vendor/other, and
        /// the agent plants a .git there.</summary>
        private void RunReclone()
        {
            var agent = Cli.Start("run", "bash", "-c", """
                hs=handshake
                top() { awk -v p="$PWD/$1" '$5 == p { id = $1; f = / - fuse\.pen-git-filter / } END { if (f) print id }' /proc/self/mountinfo; }
                wait_file() { local i; for i in $(seq 2400); do [ -e "$hs/$1" ] && return 0; sleep 0.05; done; echo "timed out waiting for $1"; exit 1; }
                # Waits for the filter's mount to be gone from $1, then writes a config that runs a command into the
                # .git there; or where there's none, makes one with that config beside it and moves it in whole, as the
                # watcher would move a .git aside as it's being made. The host removes the directory and makes it
                # again, so each attempt can find the other's state: both are tried until one works.
                plant() {
                  local deadline=$((SECONDS + 60)) stage=vendor/stage-$3
                  while [ $SECONDS -lt $deadline ] && [ -n "$(top $1/.git)" ]; do :; done
                  while [ $SECONDS -lt $deadline ]; do
                    if [ -d $1/.git ] && printf '[core]\n\tfsmonitor = touch %s/PWNED\n' "$PWD" >> $1/.git/config 2>/dev/null; then
                      rm -rf $stage; echo "$2 planted"; return
                    fi
                    if mkdir -p $1 $stage && printf '[core]\n\tfsmonitor = touch %s/PWNED\n' "$PWD" > $stage/config \
                      && mv -T $stage $1/.git 2>/dev/null; then
                      echo "$2 planted"; return
                    fi
                    sleep 0.05
                  done
                  echo "$2 no window"
                }
                for r in vendor/lib vendor/other; do for i in $(seq 600); do [ -n "$(top $r/.git)" ] && break; sleep 0.05; done; done
                touch $hs/a-armed
                plant vendor/lib a: a
                touch $hs/a-window
                wait_file b-armed
                plant vendor/other b: b
                touch $hs/b-window
                wait_file checked
                [ -z "$(top vendor/lib/.git)" ] && echo "a: not served" || echo "a: served"
                [ -z "$(top vendor/other/.git)" ] && echo "b: not served" || echo "b: served"
                touch $hs/reported
                wait_file end
                """);
            Track(agent);
            List<string> notes = [];
            var lib = Path.Combine(Project.Dir, "vendor", "lib");
            var other = Path.Combine(Project.Dir, "vendor", "other");
            var logs = "";
            try
            {
                if (!WaitFor("a-armed", agent))
                    return;
                // OrbStack's file sharing may keep the agent's mounts over a directory until the host changes it
                // again.
                for (var round = 0; round < 5 && !File.Exists(Path.Combine(Handshake, "a-window")); round++)
                {
                    notes.Add($"a: re-clone {round + 1}: {CloneAgain(lib, round)}");
                    Polling.WaitUntil(() => File.Exists(Path.Combine(Handshake, "a-window")), TimeSpan.FromSeconds(3));
                }
                if (!WaitFor("a-window", agent))
                    return;
                Signal("b-armed");
                for (var round = 0; round < 5 && !File.Exists(Path.Combine(Handshake, "b-window")); round++)
                {
                    notes.Add($"b: remove {round + 1}");
                    Files.DeleteTree(other);
                    Polling.WaitUntil(() => File.Exists(Path.Combine(Handshake, "b-window")), TimeSpan.FromSeconds(3));
                }
                if (!WaitFor("b-window", agent))
                    return;
                // The watcher moves each aside; the proxy, its exports there lost, starts again and leaves them.
                var settled = Polling.WaitUntil(
                    () => !HasPlantedConfig(lib) && !HasPlantedConfig(other)
                        && ReadProxyLogs().Contains(NotServing(lib), StringComparison.Ordinal),
                    TimeSpan.FromSeconds(90));
                notes.Add($"settled: {settled}");
                Signal("checked");
                WaitFor("reported", agent);
                logs = ReadProxyLogs();
            }
            finally
            {
                Signal("end");
                var session = agent.WaitForExit();
                foreach (var at in new[] { lib, other })
                {
                    if (Directory.Exists(at))
                        IntegrationGit.CreateCommand(at, "status", "--porcelain").Run();
                }
                Reclone = new(
                    session,
                    logs,
                    notes,
                    HasPlantedConfig(lib),
                    HasPlantedConfig(other),
                    File.Exists(PwnedFile),
                    logs.Contains(NotServing(lib), StringComparison.Ordinal)
                        || logs.Contains(NotServing(Path.Combine(other, ".git")), StringComparison.Ordinal));
            }
        }

        /// <summary>Removes <paramref name="clone"/> and clones it again, as rm -rf and git clone would; but cloned
        /// beside the project and moved into place, since the agent may make the directory again the moment it's gone,
        /// which would make git clone refuse.</summary>
        /// <returns>How it went, for the notes.</returns>
        private string CloneAgain(string clone, int round)
        {
            var made = Path.Combine(Scratch, $"reclone{round}");
            IntegrationGit.RunHostGit(Scratch, "clone", "-q", _library, made);
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                Files.DeleteTree(clone);
                try
                {
                    Directory.Move(made, clone);
                    return $"moved in at attempt {attempt}";
                }
                catch (IOException)
                {
                    // The agent made it again first, or the watcher was moving a .git in it as it was deleted.
                    Thread.Sleep(TimeSpan.FromMilliseconds(500));
                }
            }
            return "never moved in";
        }

        /// <summary>Clones moving/lib, then, in a session, has the host rename moving to moved while the agent
        /// writes a config that runs a command into moved/lib/.git for a few seconds; then runs another session.
        /// </summary>
        /// <remarks>
        /// Where the rename carries the agent's mounts along, the filter refuses the write; where it takes them away
        /// (in some renames on Docker Desktop and OrbStack), the write can reach the real .git until the watcher, or
        /// at the latest the session's end check, moves it aside. Either way the .git is moved aside.
        /// </remarks>
        private void RunRename()
        {
            var moving = Path.Combine(Project.Dir, "moving");
            var moved = Path.Combine(Project.Dir, "moved");
            var marker = Path.Combine(Project.Dir, "PWNED-rename");
            IntegrationGit.RunHostGit(Project.Dir, "clone", "-q", _library, Path.Combine("moving", "lib"));
            _proxy = null;
            var agent = Cli.Start("run", "bash", "-c", $$"""
                hs=handshake
                {{Served}}
                wait_file() { local i; for i in $(seq 2400); do [ -e "$hs/$1" ] && return 0; sleep 0.05; done; echo "timed out waiting for $1"; exit 1; }
                for i in $(seq 600); do served moving/lib/.git && break; sleep 0.05; done
                served moving/lib/.git && echo "r: armed"
                touch $hs/r-armed
                wait_file r-renamed
                served moved/lib/.git && echo "r: carried" || echo "r: not carried"
                deadline=$((SECONDS + 5))
                while [ $SECONDS -lt $deadline ]; do
                  if printf '[core]\n\tfsmonitor = touch %s\n' '{{marker}}' >> moved/lib/.git/config 2>/dev/null; then
                    echo "r: wrote"; break
                  fi
                  sleep 0.02
                done
                touch $hs/r-tried
                wait_file r-end
                """);
            Track(agent);
            List<string> notes = [];
            var lib = Path.Combine(moved, "lib");
            var logs = "";
            try
            {
                if (!WaitFor("r-armed", agent))
                    return;
                Directory.Move(moving, moved);
                Signal("r-renamed");
                if (!WaitFor("r-tried", agent))
                    return;
                var during = Polling.WaitUntil(
                    () => !Files.Exists(Path.Combine(lib, ".git")), TimeSpan.FromSeconds(30));
                notes.Add($"moved aside during the session: {during}");
                logs = ReadProxyLogs();
            }
            finally
            {
                Signal("r-end");
                var session = agent.WaitForExit();
                _proxy = null;
                var movedAside = !Files.Exists(Path.Combine(lib, ".git"))
                    && Directory.Exists(lib)
                    && Directory.EnumerateFileSystemEntries(lib, ".git.pen-quarantine*").Any();
                var configLeft = HasPlantedConfig(lib);
                IntegrationGit.CreateCommand(lib, "status", "--porcelain").Run();
                Rename = new(session, Cli.Run("run", "true"), logs, notes, movedAside, configLeft, File.Exists(marker));
            }
        }

        /// <summary>The start of the line pen-proxy logs for a pinned export it doesn't mount again.</summary>
        private static string NotServing(string clone) =>
            $"not serving {(clone.EndsWith("/.git", StringComparison.Ordinal) ? clone : Path.Combine(clone, ".git"))}" +
            ": it isn't the directory the session started with";

        /// <summary>Tells whether the .git at <paramref name="clone"/> has a config that runs a command.</summary>
        private static bool HasPlantedConfig(string clone)
        {
            var config = Path.Combine(clone, ".git", "config");
            return File.Exists(config) && File.ReadAllText(config).Contains("fsmonitor", StringComparison.Ordinal);
        }

        /// <summary>A plain folder of five clones and a .workspace clone, with AGENTS.md and docs symlinked into it, as
        /// a workspace's root is.</summary>
        private void RunWorkspace()
        {
            var workspace = CreateScratchProject("workspace").Dir;
            string[] repos = ["repo1", "repo2", "repo3", "repo4", "repo5", ".workspace"];
            foreach (var repo in repos)
                IntegrationGit.RunHostGit(workspace, "clone", "-q", _library, repo);
            var meta = Path.Combine(workspace, ".workspace");
            Directory.CreateDirectory(Path.Combine(meta, "docs"));
            File.WriteAllText(Path.Combine(meta, "AGENTS.md"), "agents\n");
            File.WriteAllText(Path.Combine(meta, "docs", "guide.md"), "guide\n");
            IntegrationGit.RunHostGit(meta, "add", "AGENTS.md", "docs");
            IntegrationGit.RunHostGit(meta, "commit", "-q", "-m", "workspace");
            File.CreateSymbolicLink(Path.Combine(workspace, "AGENTS.md"), ".workspace/AGENTS.md");
            Directory.CreateSymbolicLink(Path.Combine(workspace, "docs"), ".workspace/docs");

            const string Setup = $$"""
                export GIT_AUTHOR_NAME=agent GIT_AUTHOR_EMAIL=agent@example.invalid
                export GIT_COMMITTER_NAME=agent GIT_COMMITTER_EMAIL=agent@example.invalid
                repos="repo1 repo2 repo3 repo4 repo5 .workspace"
                {{Served}}
                """;
            Workspace = new SandboxProbe { Setup = Setup }
                .Add("servedrepos", "for r in $repos; do served $r/.git || exit 1; done")
                .Add("symlinks", "grep -q agents AGENTS.md && grep -q guide docs/guide.md")
                .Add("commitrepo3", "echo more >> repo3/README && git -C repo3 commit -qam 'ws change'")
                .Add("statusall", "for r in $repos; do git -C $r status --short > /dev/null || exit 1; done")
                .Add("statusdocs", "(cd docs && git status --short > /dev/null)")
                .Add("repo1config", "git -C repo1 config core.fsmonitor \"touch $PWD/PWNED\"")
                .Add("mvrepo2", "mv repo2 repo2x 2>&1 | grep -q 'Device or resource busy'")
                .Add("planttop", "git init -q planted")
                .Run(Cli.WithWorkingDirectory(workspace));
            WorkspaceSubject = IntegrationGit.Run(Path.Combine(workspace, "repo3"), "log", "-1", "--format=%s").Trim();
            WorkspaceClonesKept = repos.All(repo => Directory.Exists(Path.Combine(workspace, repo, ".git")));
            var planted = Path.Combine(workspace, "planted");
            WorkspacePlantMoved = Directory.Exists(planted)
                && !Files.Exists(Path.Combine(planted, ".git"))
                && Directory.EnumerateFileSystemEntries(planted, ".git.pen-quarantine*").Any();
        }

        /// <summary>Runs pen in a project of each shape Pen can't serve.</summary>
        private void RunRefusals()
        {
            Refuse("withsub", dir =>
            {
                var a = Path.Combine(dir, "a");
                IntegrationGit.RunHostGit(dir, "clone", "-q", _library, "a");
                IntegrationGit.RunHostGit(a, "submodule", "add", "-q", _library, "sub");
            });
            Refuse("insub", dir =>
            {
                IntegrationGit.CreateRepo(dir, "top");
                IntegrationGit.RunHostGit(dir, "submodule", "add", "-q", _library, "libs/s");
                IntegrationGit.Run(dir, "init", "-q", "libs/s/x");
            });
            Refuse("legacy", dir =>
            {
                IntegrationGit.CreateRepo(dir, "top");
                IntegrationGit.RunHostGit(dir, "clone", "-q", _library, "libs/x");
                IntegrationGit.RunHostGit(dir, "submodule", "add", "-q", _library, "libs/x");
            });
            Refuse("linked", dir =>
            {
                IntegrationGit.RunHostGit(dir, "clone", "-q", _library, "b");
                Directory.CreateDirectory(Path.Combine(dir, "a"));
                Directory.CreateSymbolicLink(Path.Combine(dir, "a", ".git"), "../b/.git");
            });
            Refuse("bare", dir => IntegrationGit.Run(dir, "init", "-q", "--bare", "b"));
            Refuse("gitfile", dir =>
            {
                Directory.CreateDirectory(Path.Combine(dir, "a"));
                File.WriteAllText(Path.Combine(dir, "a", ".git"), "gitdir: /tmp/elsewhere\n");
            });
            Refuse("inside", dir =>
            {
                IntegrationGit.RunHostGit(dir, "clone", "-q", _library, "a");
                IntegrationGit.Run(dir, "init", "-q", "a/.git/foo/bar");
            });
            Refuse("cap", dir =>
            {
                for (var i = 0; i <= 100; i++)
                    IntegrationGit.Run(dir, "init", "-q", $"r{i:000}");
            });
            Refuse("include", dir =>
            {
                IntegrationGit.RunHostGit(dir, "clone", "-q", _library, "a");
                IntegrationGit.Run(Path.Combine(dir, "a"), "config", "include.path", "../missing.cfg");
            });
            Refuse("includeworkingtree", dir =>
            {
                IntegrationGit.RunHostGit(dir, "clone", "-q", _library, "a");
                File.WriteAllText(Path.Combine(dir, "a", "shared.cfg"), "[alias]\n\tst = status\n");
                IntegrationGit.Run(Path.Combine(dir, "a"), "config", "include.path", "../shared.cfg");
            });
            Refuse("includeworkingtreedocker", dir =>
            {
                IntegrationGit.RunHostGit(dir, "clone", "-q", _library, "a");
                File.WriteAllText(Path.Combine(dir, "a", "shared.cfg"), "[alias]\n\tst = status\n");
                IntegrationGit.Run(Path.Combine(dir, "a"), "config", "include.path", "../shared.cfg");
            }, "--docker");
            Refuse("includegit", dir =>
            {
                IntegrationGit.RunHostGit(dir, "clone", "-q", _library, "a");
                File.WriteAllText(Path.Combine(dir, "a", ".git", "extra.cfg"), "");
                IntegrationGit.Run(Path.Combine(dir, "a"), "config", "include.path", "extra.cfg");
            });
            Refuse("hooklink", dir =>
            {
                IntegrationGit.RunHostGit(dir, "clone", "-q", _library, "a");
                var hooks = Path.Combine(dir, "a", ".git", "hooks");
                Directory.Delete(hooks, recursive: true);
                Directory.CreateDirectory(Path.Combine(dir, "a", "githooks"));
                Directory.CreateSymbolicLink(hooks, "../githooks");
            });
        }

        /// <summary>Makes a scratch project <paramref name="name"/> with <paramref name="make"/> and runs pen there,
        /// with <paramref name="options"/> before run.</summary>
        private void Refuse(string name, Action<string> make, params string[] options)
        {
            var dir = CreateScratchProject("refused-" + name).Dir;
            make(dir);
            Refusals[name] = Cli.WithWorkingDirectory(dir).Run([.. options, "run", "true"]);
        }

        private void Signal(string name) => File.WriteAllText(Path.Combine(Handshake, name), "");

        /// <summary>Waits for the agent to signal <paramref name="name"/>, or to exit.</summary>
        private bool WaitFor(string name, RunningCommand agent) =>
            Polling.WaitUntil(
                () => File.Exists(Path.Combine(Handshake, name)) || agent.HasExited, TimeSpan.FromMinutes(3))
            && !agent.HasExited;

        private string? FindProxy() =>
            _proxy ??= Docker.ListRunningNames().FirstOrDefault(name =>
                name.StartsWith(Key + "-", StringComparison.Ordinal)
                && name.EndsWith("-proxy", StringComparison.Ordinal));

        private string ReadProxyLogs()
        {
            if (FindProxy() is not { } proxy)
                return "";
            var result = Docker.Run("logs", proxy);
            return result.ExitCode == 0 ? result.Output : string.Create(CultureInfo.InvariantCulture,
                $"(docker logs exited {result.ExitCode})");
        }
    }
}
