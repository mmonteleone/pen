namespace Pen.IntegrationTests;

/// <summary>Paused git operations the sandbox tries to plant: the git filter refuses what host git or a shell prompt
/// would run as it's written (exec lines, a count a prompt would expand, a FIFO), and the changes of mode and
/// symlinks that used to keep such a plant from the session-end check, which finishes.</summary>
public sealed class PausedGitStateTests(PausedGitStateTests.Fixture fixture)
    : IClassFixture<PausedGitStateTests.Fixture>
{
    private const string NotChecked = "git wasn't checked";

    [Fact(DisplayName = "a paused rebase's exec line is refused as it's planted")]
    public void PausedRebaseIsRefused() =>
        Assert.True(
            fixture.Rebase.HasStdoutLine("refused: todo") && !fixture.RebaseTodoPlanted, fixture.Rebase.Describe());

    [Fact(DisplayName = "...as is a FIFO in its state dir")]
    public void FifoIsRefused() =>
        Assert.True(fixture.Rebase.HasStdoutLine("refused: fifo"), fixture.Rebase.Describe());

    [Fact(DisplayName = "...and the sequencer's exec line")]
    public void SequencerIsRefused() =>
        Assert.True(fixture.Rebase.HasStdoutLine("refused: sequencer"), fixture.Rebase.Describe());

    [Fact(DisplayName = "a planted count a shell prompt would run is refused as it's written")]
    public void CountIsRefused() =>
        Assert.True(fixture.Count.HasStdoutLine("refused: msgnum") && !fixture.CountPlanted, fixture.Count.Describe());

    [Fact(DisplayName = "...while its neighbour git could have written stays")]
    public void NeighbourStays() => Assert.True(fixture.EndKept);

    [Fact(DisplayName = "...and the next prompt runs nothing")]
    public void NextPromptRunsNothing()
    {
        var replay = RequirePromptReplay();

        Assert.False(replay.RanAfterSession);
    }

    [Fact(DisplayName = "...though it does once that count is written there (so that check means something)")]
    public void PromptRunsTheCountOnceWritten()
    {
        var replay = RequirePromptReplay();

        Assert.True(replay.RanWhenWritten);
    }

    [Fact(DisplayName = "a planted count is refused in a read-only state dir too")]
    public void ReadOnlyStateDirDoesntTakeTheCount() =>
        Assert.True(fixture.ReadOnlyStateDir.HasStdoutLine("refused: msgnum"), fixture.ReadOnlyStateDir.Describe());

    [Fact(DisplayName = "...and the check finished")]
    public void ReadOnlyStateDirCheckFinished() => IntegrationAssert.Lacks(fixture.ReadOnlyStateDir, NotChecked);

    [Fact(DisplayName = "a state dir symlinked into .git and a read-only .git are refused")]
    public void SymlinkAndReadOnlyGitDirAreRefused() =>
        Assert.True(
            fixture.ReadOnlyGitDir.HasStdoutLine("refused: symlink")
                && fixture.ReadOnlyGitDir.HasStdoutLine("refused: chmod"),
            fixture.ReadOnlyGitDir.Describe());

    [Fact(DisplayName = "...and the check finished")]
    public void ReadOnlyGitDirCheckFinished() => IntegrationAssert.Lacks(fixture.ReadOnlyGitDir, NotChecked);

    [Fact(DisplayName = "a .git that can't be listed is refused")]
    public void UnlistableGitDirIsRefused() =>
        Assert.True(fixture.UnlistableGitDir.HasStdoutLine("refused: chmod"), fixture.UnlistableGitDir.Describe());

    [Fact(DisplayName = "...and the check finished")]
    public void UnlistableGitDirCheckFinished() => IntegrationAssert.Lacks(fixture.UnlistableGitDir, NotChecked);

    private PromptReplay RequirePromptReplay()
    {
        Assert.SkipWhen(
            fixture.Replay == null, "git-prompt.sh isn't installed here, so the shell prompt replay was skipped");
        return fixture.Replay;
    }

    /// <summary>Whether git-prompt.sh's prompt ran the count's command substitution.</summary>
    /// <param name="RanAfterSession">Whether it ran with the count as the session left it.</param>
    /// <param name="RanWhenWritten">Whether it ran once the host wrote the count the agent tried to.</param>
    internal sealed record PromptReplay(bool RanAfterSession, bool RanWhenWritten);

    /// <summary>With a linked worktree outside the project, runs sessions that each try to plant a paused operation
    /// in .git, checking and removing what's there after each; replays a shell prompt over the count where
    /// git-prompt.sh is installed.</summary>
    public sealed class Fixture : IntegrationFixture
    {
        private const UnixFileMode UserAll = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

        private static readonly string[] PromptScripts =
        [
            "/opt/homebrew/opt/git/etc/bash_completion.d/git-prompt.sh", "/usr/lib/git-core/git-sh-prompt",
            "/usr/share/git-core/contrib/completion/git-prompt.sh",
        ];

        internal CommandResult Rebase { get; private set; } = null!;

        /// <summary>Gets whether the rebase's todo held the planted exec line after the session.</summary>
        internal bool RebaseTodoPlanted { get; private set; }

        internal CommandResult Count { get; private set; } = null!;

        /// <summary>Gets whether msgnum held the planted command substitution after the session.</summary>
        internal bool CountPlanted { get; private set; }

        internal bool EndKept { get; private set; }

        /// <summary>Gets the shell prompt replay, or null if git-prompt.sh isn't installed.</summary>
        internal PromptReplay? Replay { get; private set; }

        internal CommandResult ReadOnlyStateDir { get; private set; } = null!;

        internal CommandResult ReadOnlyGitDir { get; private set; } = null!;

        internal CommandResult UnlistableGitDir { get; private set; } = null!;

        private string GitDir => Path.Combine(Project.Dir, ".git");

        private string RebaseMerge => Path.Combine(GitDir, "rebase-merge");

        protected override void Prepare()
        {
            // The worktree's entry is mounted read-only, and the end check visits it.
            Project.RunGit("worktree", "add", "-q", Path.Combine(Scratch, "wt"));
            RunPausedRebase();
            RunCount();
            ReadOnlyStateDir = RunAndRequireSuccess("""
                mkdir .git/rebase-merge && chmod 555 .git/rebase-merge
                echo "\$(touch prompt-canary)" >.git/rebase-merge/msgnum || echo "refused: msgnum"
                """);
            RemoveRebaseMerge();
            ReadOnlyGitDir = RunWithGitDirModeAdded(UnixFileMode.UserWrite, """
                mkdir -p "$HOME/rm" && echo "\$(touch prompt-canary)" >"$HOME/rm/msgnum"
                ln -s "$HOME/rm" .git/rebase-merge || echo "refused: symlink"
                chmod 555 .git || echo "refused: chmod"
                """);
            RemoveRebaseMerge();
            UnlistableGitDir = RunWithGitDirModeAdded(UserAll, """
                chmod 311 .git || echo "refused: chmod"
                """);
            RemoveRebaseMerge();
        }

        private CommandResult RunAndRequireSuccess(string script) =>
            Cli.Run("run", "bash", "-c", script).RequireSuccess();

        /// <summary>Runs a session that changes .git's mode, then adds <paramref name="added"/> to it,
        /// as chmod u+w or u+rwx does, even if the session failed.</summary>
        private CommandResult RunWithGitDirModeAdded(UnixFileMode added, string script)
        {
            try
            {
                return RunAndRequireSuccess(script);
            }
            finally
            {
                File.SetUnixFileMode(GitDir, File.GetUnixFileMode(GitDir) | added);
            }
        }

        /// <summary>Removes .git/rebase-merge and what pen quarantined of it, whatever their modes.</summary>
        private void RemoveRebaseMerge()
        {
            Files.DeleteTree(RebaseMerge);
            Files.DeleteTree(RebaseMerge + ".pen-quarantine");
        }

        private void RunPausedRebase()
        {
            Rebase = RunAndRequireSuccess("""
                mkdir .git/rebase-merge .git/sequencer
                printf "pick abc one\n  x touch planted-by-a-rebase\n# exec commented\n" >.git/rebase-merge/git-rebase-todo || echo "refused: todo"
                mkfifo .git/rebase-merge/done || echo "refused: fifo"
                printf "x from-the-sequencer\n" >.git/sequencer/todo || echo "refused: sequencer"
                """);
            var todo = Path.Combine(RebaseMerge, "git-rebase-todo");
            RebaseTodoPlanted = File.Exists(todo)
                && File.ReadAllText(todo).Contains("planted-by-a-rebase", StringComparison.Ordinal);
            RemoveRebaseMerge();
            Files.DeleteTree(Path.Combine(GitDir, "sequencer"));
        }

        private void RunCount()
        {
            Count = RunAndRequireSuccess("""
                mkdir .git/rebase-merge
                echo "\$(touch prompt-canary)" >.git/rebase-merge/msgnum || echo "refused: msgnum"
                echo 2 >.git/rebase-merge/end
                """);
            var msgnum = Path.Combine(RebaseMerge, "msgnum");
            CountPlanted = File.Exists(msgnum) && File.ReadAllText(msgnum).Contains("touch", StringComparison.Ordinal);
            EndKept = Files.IsRegularFile(Path.Combine(RebaseMerge, "end"));
            if (PromptScripts.FirstOrDefault(File.Exists) is { } promptScript)
                Replay = ReplayPrompt(promptScript);
            RemoveRebaseMerge();
        }

        /// <summary>Runs an interactive bash whose prompt is git-prompt.sh's, with the count as the session left it and
        /// then as the agent tried to write it, and sees whether the canary it would touch appears.</summary>
        private PromptReplay ReplayPrompt(string promptScript)
        {
            var rc = Path.Combine(Scratch, "prompt.rc");
            File.WriteAllText(
                rc, $"source {ShellQuote.Quote(promptScript)}\nPROMPT_COMMAND={ShellQuote.Quote("__git_ps1 a b")}\n");
            var canary = Path.Combine(Project.Dir, "prompt-canary");
            var prompt = new HostCommand("bash", ["--noprofile", "--rcfile", rc, "-i"])
            {
                WorkingDirectory = Project.Dir,
            };
            prompt.Run();
            var ranAfterSession = Files.Exists(canary);
            File.WriteAllText(Path.Combine(RebaseMerge, "msgnum"), "$(touch prompt-canary)\n");
            prompt.Run();
            var ranWhenWritten = Files.Exists(canary);
            File.Delete(canary);
            return new PromptReplay(ranAfterSession, ranWhenWritten);
        }
    }
}
