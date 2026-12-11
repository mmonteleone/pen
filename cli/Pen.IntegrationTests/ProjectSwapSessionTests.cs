namespace Pen.IntegrationTests;

/// <summary>
/// A session whose project sits inside another session's project: the outer session's agent moves the inner project
/// aside and puts a symlink in its place that leads outside both, to a repo and a shut directory. The inner session's
/// end renames, removes and opens nothing there, and warns that the project was moved or replaced.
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
