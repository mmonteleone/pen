namespace Pen.IntegrationTests;

/// <summary>
/// What protect names is read-only in the session: the agent reads a protected file and directory but can't write,
/// create, rename or remove anything there, nor rename a directory above a nested one away; a missing directory gets a
/// placeholder; a hidden file in a protected directory stays hidden; a protected path beside a submodule's checkout
/// leaves the checkout served; a killed proxy comes back and leaves every protection as it was; and pen warns of what a
/// mount can't cover and refuses an overlap with what the git filter serves.
/// </summary>
/// <remarks>
/// Where the session ignores case, another spelling of a protected directory reaches its one mount, so it's read-only
/// too; another spelling of a protected file gets past its mount, which the session's end looks for.
/// </remarks>
public sealed class ProtectSessionTests(ProtectSessionTests.Fixture fixture)
    : IClassFixture<ProtectSessionTests.Fixture>
{
    /// <summary>A shell function that succeeds where the top mount at the path it's given, relative to the project,
    /// is the git filter's and answers.</summary>
    private const string Served = """
        served() { awk -v p="$PWD/$1" '$5 == p { f = / - fuse\.pen-git-filter / } END { exit !f }' /proc/self/mountinfo && ls "$1" > /dev/null; }
        """;

    /// <summary>Shell functions that list the mounts at the protected paths (ID, mount point and options), find
    /// pen-proxy's PID, and kill pen-proxy and wait for Docker to bring it back and the git filter to serve again,
    /// succeeding only where the mounts at the protected paths are then just as they were.</summary>
    private const string Restart = """
        protpaths=".envrc .vscode .claude .claude/settings.json tools tools/conf .idea libs libs/settings.json"
        protmounts() { awk -v p="$PWD" -v l="$protpaths" 'BEGIN { n = split(l, a, " "); for (i = 1; i <= n; i++) want[p "/" a[i]] = 1 } $5 in want { print $1, $5, $6 }' /proc/self/mountinfo; }
        proxy_pid() { for d in /proc/[0-9]*; do [ "$(cat $d/comm 2>/dev/null)" = pen-proxy ] && echo ${d#/proc/}; done; }
        restartkeeps() {
          local before after old new i
          before=$(protmounts); old=$(proxy_pid)
          [ -n "$before" ] && [ -n "$old" ] && signal_proxy 9 $old || return 1
          for i in $(seq 600); do
            new=$(proxy_pid)
            [ -n "$new" ] && [ "$new" != "$old" ] && served libs/foo && break
            sleep 0.1
          done
          after=$(protmounts)
          [ "$before" = "$after" ] || { printf 'before:\n%s\nafter:\n%s\n' "$before" "$after" >&2; return 1; }
        }
        """;

    /// <summary>Shell functions that succeed only where the command they're given fails with EROFS or EBUSY.</summary>
    private const string Errors = """
        erofs() { out=$(eval "$1" 2>&1) && return 1; case "$out" in *"Read-only file system"*) return 0;; esac; echo "$out" >&2; return 1; }
        ebusy() { out=$(eval "$1" 2>&1) && return 1; case "$out" in *"Device or resource busy"*) return 0;; esac; echo "$out" >&2; return 1; }
        """;

    [Theory(DisplayName = "the agent reads a protected file and directory")]
    [InlineData("readenvrc")]
    [InlineData("readsettings")]
    [InlineData("listvscode")]
    [InlineData("readconf")]
    public void ProtectedPathsAreReadable(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Theory(DisplayName = "writing or creating in what's protected fails with EROFS")]
    [InlineData("writeenvrc")]
    [InlineData("truncateenvrc")]
    [InlineData("chmodenvrc")]
    [InlineData("writetasks")]
    [InlineData("createinvscode")]
    [InlineData("mkdirinvscode")]
    [InlineData("writesettings")]
    [InlineData("createinconf")]
    [InlineData("writebeside")]
    public void WritesAreReadOnly(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Theory(DisplayName = "renaming or removing what's protected fails with EBUSY: each is a mount point")]
    [InlineData("mvenvrc")]
    [InlineData("rmenvrc")]
    [InlineData("mvvscode")]
    [InlineData("rmdirvscode")]
    [InlineData("mvsettings")]
    [InlineData("rmsettings")]
    [InlineData("mvconf")]
    public void RenamesAreRefused(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Theory(DisplayName = "a directory above a nested protected path can't be renamed away (EBUSY)")]
    [InlineData("mvclaude")]
    [InlineData("mvtools")]
    public void ParentsCantBeRenamed(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Theory(DisplayName = "...but stay writable beside the protected path")]
    [InlineData("writeinclaude")]
    [InlineData("writeintools")]
    public void ParentsStayWritable(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Theory(DisplayName = "a missing protected directory gets a placeholder, mounted read-only")]
    [InlineData("placeholderthere")]
    [InlineData("createinplaceholder")]
    [InlineData("mvplaceholder")]
    public void PlaceholderIsMounted(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Fact(DisplayName = "...and stays on the host after the session")]
    public void PlaceholderStaysOnTheHost() => Assert.True(fixture.PlaceholderAfter);

    [Fact(DisplayName = "a hidden file in a protected directory still reads empty")]
    public void HiddenInProtectedStaysEmpty() => IntegrationAssert.HasLine(fixture.Probes, "ok: hiddeninvscode");

    [Fact(DisplayName = "the submodule beside a protected path is still served, and git works in it")]
    public void SubmoduleBesideIsServed() => IntegrationAssert.HasLine(fixture.Probes, "ok: servedbeside");

    [Fact(DisplayName = "each protected path, and each directory holding one, is one mount")]
    public void OneMountEach() => IntegrationAssert.HasLine(fixture.Probes, "ok: onemounteach");

    [Fact(DisplayName = "a killed proxy comes back and leaves every protection as it was, neither stacked nor undone")]
    public void ARestartKeepsTheProtections() => IntegrationAssert.HasLine(fixture.Probes, "ok: restartkeeps");

    [Theory(DisplayName = "...and what's protected is still read-only and can't be renamed after it")]
    [InlineData("afterrestartenvrc")]
    [InlineData("afterrestartvscode")]
    [InlineData("afterrestartmvclaude")]
    [InlineData("afterrestartserved")]
    public void ProtectedAfterARestart(string probe) => IntegrationAssert.HasLine(fixture.Probes, $"ok: {probe}");

    [Fact(DisplayName = "where the session ignores case, another spelling of a protected directory is read-only too")]
    public void OtherSpellingOfADirIsReadOnly()
    {
        Assert.SkipUnless(fixture.SessionFolds, fixture.NoFoldingNote);

        IntegrationAssert.HasLine(fixture.Probes, "ok: createinvscodeupper");
    }

    [Fact(DisplayName = "...and looking it up doesn't make the proxy protect it again")]
    public void AnotherSpellingKeepsTheProxy() => IntegrationAssert.HasLine(fixture.Probes, "ok: spellingkeeps");

    [Fact(DisplayName = "pen says what's hidden and what's protected")]
    public void SaysWhatsProtected() =>
        IntegrationAssert.HasLine(
            fixture.Probes,
            "pen: hidden from the agent: .vscode/.env; protected: .claude/settings.json, .envrc, .idea/, .vscode/, libs/settings.json and 1 more");

    [Fact(DisplayName = "pen warns that a missing protected file can be created")]
    public void WarnsOfAMissingFile() =>
        IntegrationAssert.HasLine(
            fixture.Probes,
            "pen: warning: .mcp.json, which you protect, doesn't exist, so the agent can create it: create it (even empty) to protect it");

    [Fact(DisplayName = "where the host ignores case, pen warns that another spelling gets past a file's mount")]
    public void WarnsWhereTheHostFoldsCase()
    {
        Assert.SkipUnless(fixture.HostFolds, "skipped: the host is case-sensitive");

        IntegrationAssert.HasLine(
            fixture.Probes,
            "pen: warning: this project's filesystem isn't known to be case-sensitive: the agent may write a protected file under another spelling (.ENVRC for .envrc), which the session's end checks for; protect its directory to block it");
    }

    [Fact(DisplayName = "the protected files are byte-identical after the session")]
    public void ProtectedFilesAreUnchanged() => Assert.Equal(fixture.ProtectedBefore, fixture.ProtectedAfter);

    // Output cut short must fail here, not look like a session whose probes all failed.
    [Fact(DisplayName = "the session got to the end")]
    public void SessionGotToTheEnd() => IntegrationAssert.HasLine(fixture.Probes, "ok: finishline");

    [Fact(DisplayName = "protecting a path that holds a submodule's checkout refuses the start")]
    public void OverlapWithACheckoutRefuses() =>
        IntegrationAssert.Refused(
            fixture.Overlap,
            "protect: \"libs/\" is libs, which holds libs/foo, a submodule's checkout or a nested repo's .git, which pen's git filter serves, so it can't be protected as well: protect another path");

    [Fact(DisplayName = "...before the agent runs")]
    public void OverlapNeverRan() =>
        Assert.DoesNotContain("agent ran", fixture.Overlap.Output, StringComparison.Ordinal);

    [Fact(DisplayName = "with --docker, pen warns that dind's containers can change what's protected")]
    public void DockerWarns() =>
        Assert.True(
            fixture.DockerSession.OutputLines.Contains(
                "pen: warning: protected files and directories aren't read-only with --docker in the containers the agent starts in Docker-in-Docker, which can change them"),
            fixture.DockerSession.Describe());

    [Fact(DisplayName = "nothing is left running")]
    public void NothingIsLeftRunning() => Assert.Equal(0, fixture.ContainersAtEnd);

    /// <summary>Makes a project with files host tools act on and a submodule beside one, protects them from user and
    /// project config, and runs a session that reads, writes, renames and removes them; then one that protects the
    /// submodule's parent and one with --docker.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        private const string CaseMarker = "integration-case-marker";

        private const string ProjectConfig = """
            protect = [".vscode/", ".claude/settings.json", "tools/conf/", ".idea/", ".mcp.json", "libs/settings.json"]
            hide = [".vscode/.env"]
            """;

        internal ProbeResult Probes { get; private set; } = null!;

        internal CommandResult Overlap { get; private set; } = null!;

        internal CommandResult DockerSession { get; private set; } = null!;

        internal bool HostFolds { get; private set; }

        internal bool SessionFolds { get; private set; }

        internal string NoFoldingNote { get; private set; } = null!;

        internal bool PlaceholderAfter { get; private set; }

        internal IReadOnlyList<string> ProtectedBefore { get; private set; } = [];

        internal IReadOnlyList<string> ProtectedAfter { get; private set; } = [];

        internal int ContainersAtEnd { get; private set; }

        private string[] ProtectedFiles =>
        [
            .. new[] { ".envrc", ".vscode/tasks.json", ".vscode/.env", ".claude/settings.json", "tools/conf/build.json",
                "libs/settings.json" }.Select(relative => Path.Combine(Project.Dir, relative)),
        ];

        protected override void Prepare()
        {
            AddSubmodule();
            WriteProjectFile(".envrc", "export SECRET=host");
            WriteProjectFile(".vscode/tasks.json", "{\"tasks\": []}");
            WriteProjectFile(".vscode/.env", "TOKEN=host-only");
            WriteProjectFile(".claude/settings.json", "{\"hooks\": {}}");
            WriteProjectFile("tools/conf/build.json", "{}");
            WriteProjectFile("libs/settings.json", "{}");
            WriteProjectFile(".pen/config.toml", ProjectConfig);
            Home.WriteConfig("protect = [\".envrc\"]");
            WriteProjectFile(CaseMarker, "marker");
            HostFolds = File.Exists(Path.Combine(Project.Dir, CaseMarker.ToUpperInvariant()));
            ProtectedBefore = [.. ProtectedFiles.Select(Files.HashFile)];

            RunProbes();
            PlaceholderAfter = Directory.Exists(Path.Combine(Project.Dir, ".idea"));
            ProtectedAfter = [.. ProtectedFiles.Select(Files.HashFile)];

            WriteProjectFile(".pen/config.toml", "protect = [\"libs/\"]");
            Overlap = Cli.Run("run", "sh", "-c", "echo 'agent ran'");
            WriteProjectFile(".pen/config.toml", ProjectConfig);
            DockerSession = Cli.Run("--docker", "run", "true");
            ContainersAtEnd = Docker.CountContainers(Key);
        }

        private void RunProbes()
        {
            const string Setup = $$"""
                export GIT_AUTHOR_NAME=agent GIT_AUTHOR_EMAIL=agent@example.invalid
                export GIT_COMMITTER_NAME=agent GIT_COMMITTER_EMAIL=agent@example.invalid
                {{Errors}}
                {{Served}}
                {{AgentScripts.SignalFunctions}}
                {{Restart}}
                """;
            Probes = new SandboxProbe { Setup = Setup }
                .Add("readenvrc", "grep -q 'SECRET=host' .envrc")
                .Add("readsettings", "grep -q hooks .claude/settings.json")
                .Add("listvscode", "ls .vscode | grep -q tasks.json")
                .Add("readconf", "test -f tools/conf/build.json")
                .Add("writeenvrc", "erofs 'echo x >> .envrc'")
                .Add("truncateenvrc", "erofs ': > .envrc'")
                .Add("chmodenvrc", "erofs 'chmod 600 .envrc'")
                .Add("writetasks", "erofs 'echo x >> .vscode/tasks.json'")
                .Add("createinvscode", "erofs 'touch .vscode/new.json'")
                .Add("mkdirinvscode", "erofs 'mkdir .vscode/sub'")
                .Add("writesettings", "erofs 'echo x >> .claude/settings.json'")
                .Add("createinconf", "erofs 'touch tools/conf/new.json'")
                .Add("writebeside", "erofs 'echo x >> libs/settings.json'")
                .Add("mvenvrc", "ebusy 'mv .envrc envrc2'")
                .Add("rmenvrc", "ebusy 'rm -f .envrc'")
                .Add("mvvscode", "ebusy 'mv .vscode vscode2'")
                .Add("rmdirvscode", "ebusy 'rmdir .vscode'")
                .Add("mvsettings", "ebusy 'mv .claude/settings.json .claude/s2.json'")
                .Add("rmsettings", "ebusy 'rm -f .claude/settings.json'")
                .Add("mvclaude", "ebusy 'mv .claude claude2'")
                .Add("mvtools", "ebusy 'mv tools tools2'")
                .Add("mvconf", "ebusy 'mv tools/conf tools/conf2'")
                .Add("writeinclaude", "echo x > .claude/other.json && rm .claude/other.json")
                .Add("writeintools", "echo x > tools/other && rm tools/other")
                .Add("placeholderthere", "test -d .idea && [ -z \"$(ls -A .idea)\" ]")
                .Add("createinplaceholder", "erofs 'touch .idea/workspace.xml'")
                .Add("mvplaceholder", "ebusy 'mv .idea idea2'")
                .Add("hiddeninvscode", "test -e .vscode/.env && ! grep -q host-only .vscode/.env")
                .Add("servedbeside", "served libs/foo && git -C libs/foo status --short > /dev/null")
                // Before another spelling of .vscode is looked up: on a host that ignores case, the mount table may
                // name the mount by the spelling looked up last.
                // One mount at each path: the 6 protected read-only, and .claude, tools and libs, which hold one,
                // bound over themselves and writable.
                .Add("onemounteach", "[ \"$(protmounts | awk '$3 ~ /^ro,/' | wc -l)\" -eq 6 ] " +
                    "&& [ \"$(protmounts | awk '$3 ~ /^rw,/' | wc -l)\" -eq 3 ]")
                .Add("restartkeeps", "restartkeeps")
                .Add("afterrestartenvrc", "erofs 'echo x >> .envrc'")
                .Add("afterrestartvscode", "erofs 'touch .vscode/after.json'")
                .Add("afterrestartmvclaude", "ebusy 'mv .claude claude2'")
                .Add("afterrestartserved", "served libs/foo && git -C libs/foo status --short > /dev/null")
                .Add("createinvscodeupper", "erofs 'touch .VSCODE/upper.json'")
                // Where the session ignores case, the lookups above can leave the mount table naming .vscode's mount
                // .VSCODE: still .vscode's, which the proxy keeps watching without protecting it again.
                .Add("spellingkeeps", "old=$(proxy_pid); ls .VSCODE .Claude/settings.json > /dev/null 2>&1; " +
                    "sleep 3; [ -n \"$old\" ] && [ \"$(proxy_pid)\" = \"$old\" ] && served libs/foo")
                .Add("foldcheck", $"grep -q marker {CaseMarker.ToUpperInvariant()}")
                .Add("finishline", "true")
                .Run(Cli);
            Probes.Session.RequireSuccess();
            SessionFolds = Probes.HasPassed("foldcheck");
            NoFoldingNote = HostFolds
                ? "the host ignores case but the session doesn't: only the host's files could be checked"
                : "skipped: this filesystem is case-sensitive, so .VSCODE isn't .vscode";
        }

        /// <summary>Adds libs/foo, a submodule, beside libs/settings.json.</summary>
        private void AddSubmodule()
        {
            var foo = Path.Combine(Scratch, "foosrc");
            IntegrationGit.CreateRepo(foo, "foosrc");
            File.WriteAllText(Path.Combine(foo, "README"), "foo\n");
            IntegrationGit.RunHostGit(foo, "add", "README");
            IntegrationGit.RunHostGit(foo, "commit", "-q", "-m", "readme");
            IntegrationGit.RunHostGit(Project.Dir, "submodule", "add", "-q", foo, "libs/foo");
            IntegrationGit.RunHostGit(Project.Dir, "commit", "-q", "-m", "submodule");
        }

        private void WriteProjectFile(string relative, string text)
        {
            var path = Path.Combine(Project.Dir, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text + "\n");
        }
    }
}
