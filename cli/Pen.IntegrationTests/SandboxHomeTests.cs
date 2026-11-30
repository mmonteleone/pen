namespace Pen.IntegrationTests;

/// <summary>The sandbox home is a host dir: what a session writes there is on the host and in a session running
/// alongside it, and the end check names a repo the agent made in the dirs it scans.</summary>
public sealed class SandboxHomeTests(SandboxHomeTests.Fixture fixture) : IClassFixture<SandboxHomeTests.Fixture>
{
    private const string Warning = "pen: warning: the sandbox home ";

    [Fact(DisplayName = "a file a session writes to ~/x is in the sandbox home on the host")]
    public void WrittenFileIsOnTheHost() => Assert.Equal("from-first", fixture.OnHost);

    [Fact(DisplayName = "...and a second session running alongside it reads it")]
    public void ConcurrentSessionReadsIt() =>
        Assert.True(fixture.Second.CapturedStdout == "from-first", fixture.Second.Describe());

    [Fact(DisplayName = "...and the first reads what the second wrote")]
    public void FirstReadsWhatTheSecondWrote() =>
        Assert.True(fixture.First.HasStdoutLine("from-second"), fixture.First.Describe());

    [Fact(DisplayName = "a session that makes no repo in the home ends without the repo warning")]
    public void NoRepoNoWarning() =>
        Assert.True(
            !fixture.First.Output.Contains(Warning, StringComparison.Ordinal)
                && !fixture.Second.Output.Contains(Warning, StringComparison.Ordinal),
            $"{fixture.First.Describe()}\n{fixture.Second.Describe()}");

    [Fact(DisplayName = "a .git made in ~/.claude is named in the end check's warning")]
    public void RepoInClaudeIsNamed() =>
        Assert.True(
            fixture.Repo.Output.Contains(Warning, StringComparison.Ordinal)
                && fixture.Repo.Output.Contains("\n  .claude/plugins/x/.git\n", StringComparison.Ordinal),
            fixture.Repo.Describe());

    [Fact(DisplayName = "...and left where it is")]
    public void RepoIsLeft() => Assert.True(fixture.RepoLeft);

    [Fact(DisplayName = "...while one outside the dirs it scans (~/go/pkg/mod) isn't named")]
    public void RepoOutsideTheScannedDirsIsNotNamed() =>
        Assert.True(!fixture.Repo.Output.Contains("go/pkg/mod", StringComparison.Ordinal), fixture.Repo.Describe());

    /// <summary>Runs a session that writes ~/x and waits for ~/y, reads ~/x on the host, then runs a second session
    /// that reads ~/x and writes ~/y; then a session that makes a repo in ~/.claude and one in ~/go/pkg/mod.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        internal string OnHost { get; private set; } = null!;

        internal CommandResult First { get; private set; } = null!;

        internal CommandResult Second { get; private set; } = null!;

        internal CommandResult Repo { get; private set; } = null!;

        internal bool RepoLeft { get; private set; }

        protected override void Prepare()
        {
            var home = Path.Combine(RuntimeDir, "home");
            var written = Path.Combine(home, "x");
            var first = Track(Cli.Start("run", "bash", "-c", """
                echo from-first >~/x
                for i in $(seq 600); do [ -e ~/y ] && break; sleep 0.1; done
                cat ~/y
                """));
            var wrote = Polling.WaitUntil(
                () => File.Exists(written) && File.ReadAllText(written) == "from-first\n", TimeSpan.FromSeconds(60));
            if (!wrote)
            {
                throw new InvalidOperationException($"the first session wrote no ~/x: {first.OutputSoFar}");
            }
            OnHost = File.ReadAllText(written).TrimEnd('\n');
            Second = Cli.Run("run", "bash", "-c", "cat ~/x && echo from-second >~/y");
            First = first.WaitForExit();

            Repo = Cli.Run("run", "bash", "-c", "git init -q ~/.claude/plugins/x && git init -q ~/go/pkg/mod/m");
            RepoLeft = Directory.Exists(Path.Combine(home, ".claude", "plugins", "x", ".git"));
        }
    }
}
