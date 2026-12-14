using System.Diagnostics;

namespace Pen.IntegrationTests;

/// <summary>
/// A session whose project sits inside another session's project: the outer session's agent moves the inner project
/// aside and puts a symlink in its place that leads outside both, to a repo and a shut directory. The inner session's
/// end renames, removes and opens nothing there, and warns that the project was moved or replaced. And a session whose
/// project dir, a folder holding a clone, the host renames while it runs, which ends it within moments, whether the
/// engine's file sharing took the agent's mounts away or carried them along.
/// </summary>
public sealed class ProjectSwapSessionTests(ProjectSwapSessionTests.Fixture fixture)
    : IClassFixture<ProjectSwapSessionTests.Fixture>
{
    [Fact(DisplayName = "the outer session's agent swapped the inner project for a symlink")]
    public void TheOuterAgentSwappedTheInnerProject() =>
        Assert.True(fixture.Swapped && fixture.Outer.ExitCode == 0, fixture.Outer.Describe());

    [Fact(DisplayName = "the inner session's end renames nothing where the symlink leads")]
    public void NothingWhereTheSymlinkLeadsIsRenamed() =>
        Assert.True(fixture.VictimRepoIntact && fixture.VictimQuarantined.Count == 0,
            $"{string.Join(", ", fixture.VictimQuarantined)}\n{fixture.Inner.Describe()}");

    [Fact(DisplayName = "...and opens no shut directory there")]
    public void NoShutDirectoryThereIsOpened() =>
        Assert.True(fixture.ShutModeKept, fixture.Inner.Describe());

    [Fact(DisplayName = "...and warns, naming the project and that it was moved or replaced")]
    public void TheEndWarnsOfTheSwap()
    {
        IntegrationAssert.Contains(fixture.Inner,
            $"{fixture.InnerDir} isn't the directory the session started with");
        IntegrationAssert.Contains(fixture.Inner, "moved or replaced during the session");
    }

    [Fact(DisplayName = "a session whose project dir the host renames ends within seconds, saying why")]
    public void ARenamedProjectEndsTheSession()
    {
        IntegrationAssert.Contains(fixture.Renamed,
            $"{fixture.RenamedDir} was moved or replaced during the session, so the session is ending");
        Assert.True(fixture.RenamedEndedWithin < TimeSpan.FromSeconds(20),
            $"it ended {fixture.RenamedEndedWithin} after the rename; {fixture.Renamed.Describe()}");
    }

    [Fact(DisplayName = "...and its end says to check the moved project's git dirs before running git there")]
    public void TheEndAdvisesCheckingTheMovedProject()
    {
        // Nothing at the old path, or a directory Docker made there for a container it started meanwhile.
        Assert.True(
            fixture.Renamed.Output.Contains($"{fixture.RenamedDir} isn't there any more", StringComparison.Ordinal)
            || fixture.Renamed.Output.Contains($"{fixture.RenamedDir} isn't the directory the session started with",
                StringComparison.Ordinal),
            fixture.Renamed.Describe());
        IntegrationAssert.Contains(fixture.Renamed, "check the config and hooks of its git dirs (its own .git, and " +
            "those of the repos nested in it and of its submodules) before running git in them");
    }

    /// <summary>Runs a session in a directory inside a plain folder, and while it runs, a session in the folder
    /// whose agent swaps the inner directory for a symlink to a directory outside both; then ends the inner
    /// session.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        internal CommandResult Outer { get; private set; } = null!;

        internal CommandResult Inner { get; private set; } = null!;

        internal string InnerDir { get; private set; } = null!;

        internal bool Swapped { get; private set; }

        internal bool VictimRepoIntact { get; private set; }

        internal IReadOnlyList<string> VictimQuarantined { get; private set; } = [];

        internal bool ShutModeKept { get; private set; }

        internal string RenamedDir { get; private set; } = null!;

        internal CommandResult Renamed { get; private set; } = null!;

        internal TimeSpan RenamedEndedWithin { get; private set; }

        protected override void Prepare()
        {
            var outer = CreateScratchProject("outer").Dir;
            InnerDir = CreateScratchProject(Path.Combine("outer", "inner")).Dir;
            var victim = Path.Combine(Scratch, "victim");
            var planted = Path.Combine(victim, "r");
            IntegrationGit.CreateRepo(planted, "r");
            var shut = Path.Combine(victim, "shut");
            IntegrationGit.CreateRepo(Path.Combine(shut, "s"), "s");
            File.SetUnixFileMode(shut, UnixFileMode.UserExecute);
            try
            {
                Run(outer, victim);
                VictimRepoIntact = Directory.Exists(Path.Combine(planted, ".git"))
                    && File.Exists(Path.Combine(planted, ".git", "HEAD"));
                ShutModeKept = File.GetUnixFileMode(shut) == UnixFileMode.UserExecute;
            }
            finally
            {
                File.SetUnixFileMode(shut, (UnixFileMode)0b111_101_101);
            }
            VictimQuarantined = [.. Directory.EnumerateFileSystemEntries(victim, "*.pen-quarantine*",
                SearchOption.AllDirectories)];
            RunRenamed();
        }

        /// <summary>Starts a session in a folder holding a clone, renames the folder once the agent runs, and waits for
        /// the session to end, which the agent's command, left alone, would after a minute; then names it back.
        /// </summary>
        private void RunRenamed()
        {
            RenamedDir = CreateScratchProject("renamed").Dir;
            IntegrationGit.CreateRepo(Path.Combine(RenamedDir, "lib"), "lib");
            var moved = RenamedDir + ".moved";
            var session = Track(Cli.WithWorkingDirectory(RenamedDir).Start("run", "bash", "-c",
                "touch running; for i in $(seq 600); do sleep 0.1; done"));
            if (!Polling.WaitUntil(() => File.Exists(Path.Combine(RenamedDir, "running")), TimeSpan.FromSeconds(120)))
                throw new InvalidOperationException($"the session didn't start: {session.OutputSoFar}");
            Directory.Move(RenamedDir, moved);
            var renamedAt = Stopwatch.StartNew();
            try
            {
                if (!Polling.WaitUntil(() => session.HasExited, TimeSpan.FromSeconds(90)))
                    throw new InvalidOperationException($"the session didn't end: {session.OutputSoFar}");
                RenamedEndedWithin = renamedAt.Elapsed;
                Renamed = session.WaitForExit();
            }
            finally
            {
                // Docker makes a bind's missing source as it starts a container (a proxy it restarts, say), so
                // something can be at the old path by now: the scratch directory's, made during this run.
                if (Directory.Exists(RenamedDir))
                    Directory.Delete(RenamedDir, recursive: true);
                Directory.Move(moved, RenamedDir);
            }
        }

        /// <summary>Starts the inner session, has the outer session's agent swap it, then lets the inner one end.
        /// </summary>
        private void Run(string outer, string victim)
        {
            var moved = InnerDir + ".moved";
            var inner = Track(Cli.WithWorkingDirectory(InnerDir).Start("run", "bash", "-c",
                "touch running; while [ ! -e done ]; do sleep 0.1; done"));
            if (!Polling.WaitUntil(() => File.Exists(Path.Combine(InnerDir, "running")), TimeSpan.FromSeconds(120)))
                throw new InvalidOperationException($"the inner session didn't start: {inner.OutputSoFar}");
            Outer = Cli.WithWorkingDirectory(outer).Run("run", "bash", "-c",
                $"mv inner inner.moved && ln -s {ShellQuote.Quote(victim)} inner");
            Swapped = new FileInfo(InnerDir).LinkTarget == victim && Directory.Exists(moved);
            File.WriteAllText(Path.Combine(moved, "done"), "");
            Inner = inner.WaitForExit();
        }
    }
}
