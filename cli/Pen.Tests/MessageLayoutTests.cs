namespace Pen.Tests;

/// <summary>
/// The exact text of Pen's multi-line messages: the label once on the headline, details indented 2 spaces and nested
/// ones 4, the hint last, and color only on the label.
/// </summary>
public class MessageLayoutTests
{
    private const string Esc = "\u001b";
    private const string Reset = Esc + "[0m";
    private const string WarningLabel = Esc + "[2mpen:" + Reset + " " + Esc + "[33mwarning:" + Reset + " ";
    private const string ErrorLabel = Esc + "[2mpen:" + Reset + " " + Esc + "[31merror:" + Reset + " ";

    private static readonly IReadOnlyList<Quarantined> Moved =
    [
        new Quarantined.Moved("/p/.git/hooks", "/p/.git/hooks.pen-quarantine", "hooks run on this machine"),
        new Quarantined.LinkRemoved("/p/docs", "it leads into the git dir", ".git/foo"),
        new Quarantined.Failed("/p/.git/config", "it changed. COULD NOT MOVE IT (busy)"),
    ];

    [Fact]
    public void TheMovedFilesWarning_ListsEachUnderItsSection_WithTheRestoreCommandsNested()
    {
        const string Body =
            "this session left git files that would make git on this machine run code from the sandbox.\n" +
            "  Some have been moved out of git's way, or removed; the rest say why pen couldn't:\n" +
            "    .git/hooks → .git/hooks.pen-quarantine\n" +
            "      hooks run on this machine\n" +
            "    docs (a symlink to .git/foo) removed\n" +
            "      it leads into the git dir\n" +
            "    .git/config\n" +
            "      it changed. COULD NOT MOVE IT (busy)\n" +
            "  Inspect each one before putting it back (a hook or a core.* setting in its config runs on this " +
            "machine). To restore one:\n" +
            "    mv -n '/p/.git/hooks.pen-quarantine' '/p/.git/hooks'\n" +
            "    ln -s '.git/foo' '/p/docs'";
        var warning = GitCheckWording.Warning("/p", Moved, afterSession: true);

        Assert.Equal("pen: warning: " + Body, warning.Format(MessageLevel.Warning));
        Assert.Equal(WarningLabel + Body, warning.Format(MessageLevel.Warning, color: true));
    }

    [Fact]
    public void TheMovedFilesWarning_SaysTheRepoHasThem_WhenNoSessionEnded()
    {
        var warning = GitCheckWording.Warning("/p", Moved, afterSession: false);

        Assert.Equal(
            "this repo has git files that would make git on this machine run code from the sandbox.",
            warning.Headline);
        Assert.Equal(GitCheckWording.Warning("/p", Moved, afterSession: true).Details, warning.Details);
    }

    [Fact]
    public void AMovedRepoWithAnInnerRename_GetsBothMovesInOneCommand()
    {
        var moved = new Quarantined.Moved("/p/sub/.git", "/p/sub/.git.pen-quarantine", "a nested repo",
            new InnerRename("/p/sub/.git/HEAD", "/p/sub/.git/HEAD.pen-quarantine"));

        var details = GitCheckWording.Warning("/p", [moved], afterSession: true).Details;

        Assert.Equal(
            "  mv -n '/p/sub/.git.pen-quarantine' '/p/sub/.git' && " +
                "mv -n '/p/sub/.git/HEAD.pen-quarantine' '/p/sub/.git/HEAD'",
            details[^1]);
    }

    /// <summary>
    /// A moved-aside repo left its path empty, so its command won't replace what's there by now; a protected file's
    /// changed version is meant to replace the original written back there.
    /// </summary>
    [Fact]
    public void OnlyAWrittenBackFilesCommand_ReplacesWhatsAtThePath()
    {
        Quarantined[] moved =
        [
            new Quarantined.Moved("/p/sub/.git", "/p/sub/.git.pen-quarantine", "a nested repo"),
            new Quarantined.Moved("/p/.git/config", "/p/.git/config.pen-quarantine", "it changed",
                OriginalWrittenBack: true),
        ];

        var details = GitCheckWording.Warning("/p", moved, afterSession: true).Details;

        Assert.Equal(
            [
                "  mv -n '/p/sub/.git.pen-quarantine' '/p/sub/.git'",
                "  mv '/p/.git/config.pen-quarantine' '/p/.git/config'",
            ],
            details.TakeLast(2));
    }

    /// <summary>
    /// A directory moved aside from a protected file's path can't be renamed over the original written back there, so
    /// its command removes that file first; a file moved aside from there keeps its plain command.
    /// </summary>
    [Fact]
    public void ADirectoryMovedAsideOverAWrittenBackFile_GetsACommandThatRemovesTheFileFirst()
    {
        Quarantined[] moved =
        [
            new Quarantined.Moved("/p/.git/config", "/p/.git/config.pen-quarantine", "not a file",
                OriginalWrittenBack: true, ToIsDirectory: true),
            new Quarantined.Moved("/p/.git/a b", "/p/.git/a b.pen-quarantine", "not a file",
                OriginalWrittenBack: true),
        ];

        var details = GitCheckWording.Warning("/p", moved, afterSession: true).Details;

        Assert.Equal(
            [
                "  rm -f '/p/.git/config' && mv -n '/p/.git/config.pen-quarantine' '/p/.git/config'",
                "  mv '/p/.git/a b.pen-quarantine' '/p/.git/a b'",
            ],
            details.TakeLast(2));
    }

    [Fact]
    public void TheNotCheckedWarning_EndsWithWhatToInspect_AsTheHint()
    {
        const string Body =
            "git wasn't checked: don't run git here (/p).\n" +
            "  The check for files that make git on this machine run code from the sandbox couldn't finish: busy\n" +
            "  Your shell prompt and IDE may run git too, so keep them out of this directory.\n" +
            "  hint: Inspect its .git (config, hooks, modules, rebase-merge, rebase-apply, sequencer) and any repos " +
            "nested in it by hand first.";
        var warning = GitCheckWording.NotCheckedWarning("/p", "busy");

        Assert.Equal("pen: warning: " + Body, warning.Format(MessageLevel.Warning));
        Assert.Equal(WarningLabel + Body, warning.Format(MessageLevel.Warning, color: true));
    }

    [Fact]
    public void TheNotCheckedWarning_AfterAFailedMove_SaysHowToClearWhatStopsIt_TheAclIncluded()
    {
        var warning = GitCheckWording.NotCheckedWarning("/p", "busy", failedMoves: true);

        Assert.EndsWith("nested in it by hand first. For what pen couldn't move, clear what stops the rename, such " +
            "as a file flag (chflags on macOS, chattr on Linux), a deny delete ACL (chmod -N on macOS; Docker " +
            "Desktop can leave one) or a mount.", warning.Hint);
    }

    [Fact]
    public void TheOutsideReposWarning_NamesEachRepo_WithWhatWasFoundThereNested()
    {
        var warning = GitCheckWording.OutsideReposWarning(
        [
            new("/m/r1/.git", ["config sets core.fsmonitor", "hooks can't be listed"]),
            new("/m/bare.git", ["pen couldn't finish checking it: busy"]),
        ]);

        Assert.Equal(
            "pen: warning: don't run git in these 2 repos outside the project, or in any of their worktrees.\n" +
                "  /m/r1 (its git dir /m/r1/.git):\n" +
                "    config sets core.fsmonitor\n" +
                "    hooks can't be listed\n" +
                "  /m/bare.git (its git dir /m/bare.git):\n" +
                "    pen couldn't finish checking it: busy\n" +
                "  A privileged container in Docker-in-Docker could have changed what git on this machine runs " +
                "there. Pen can't take a setting out of a config file without the rest of it, so it leaves what's " +
                "named above in place, and git runs it in any worktree of the repo: keep your shell prompt, IDE and " +
                "scripts out of all of them until it's gone.\n" +
                "  hint: Inspect each one's config, its config.worktree files and what they include, and remove the " +
                "lines you didn't add.",
            warning.Format(MessageLevel.Warning));
        Assert.StartsWith("don't run git in this repo outside the project",
            GitCheckWording.OutsideReposWarning([new("/m/r1/.git", ["x"])]).Headline);
    }

    [Fact]
    public void TheKeptCopiesAdvice_IsANote_WithTheCommandOnItsHeadline()
    {
        var advice = GitCheckWording.KeptCopiesAdvice(new SessionDir("k", "/s/1"), ["/p/a b"]);

        Assert.Equal(
            "pen: To restore the good copies pen kept, run this, as one line: chmod u+rwx '/p/a b' && pen true\n" +
                "  Only if that can't work: rm -r '/s/1' discards them and accepts what's on disk. Compare first " +
                "with the copies in '/s/1/protected' (manifest.json lists them).",
            advice.Format(MessageLevel.Note));
    }

    [Fact]
    public void ThePausedOperationsWarning_NestsNotesUnderEachOperation_AndCountsTheRest()
    {
        List<PausedOp> paused =
        [
            new("/p/.git/rebase-merge", "a paused rebase",
                [new("exec lines in git-rebase-todo:", ["exec make", "exec rm -rf x"], More: 3)]),
            .. Enumerable.Range(0, RepoGuard.MaxListed).Select(i =>
                new PausedOp($"/p/.git/worktrees/w{i}/sequencer", "a paused cherry-pick or revert",
                    i == 0 ? [new("it may hold paused state", [])] : [])),
        ];
        const string Body =
            "git has paused operations here. They may be yours, but the sandbox could write to them, and continuing " +
            "one runs what it says on this machine:\n" +
            "  .git/rebase-merge: a paused rebase\n" +
            "    exec lines in git-rebase-todo:\n" +
            "      exec make\n" +
            "      exec rm -rf x\n" +
            "      … and 3 more\n";
        var warning = PausedGit.Warning("/p", paused);
        var text = warning.Format(MessageLevel.Warning);

        Assert.StartsWith("pen: warning: " + Body, text);
        Assert.EndsWith(
            "\n  .git/worktrees/w8/sequencer: a paused cherry-pick or revert\n" +
                "  … and 1 more\n" +
                "  A short entry isn't a clean bill: pen parses only the todo files, the merge strategy and git " +
                "apply's options, and can't vouch for what a pick brings in or the text reword opens in your editor.\n" +
                "  hint: Inspect each one before git rebase --continue or --skip (or the same for git am, " +
                "cherry-pick or revert).",
            text);
        Assert.StartsWith(WarningLabel + Body, warning.Format(MessageLevel.Warning, color: true));
    }

    [Fact]
    public void TheHomeScan_GivesEachProblemAWarningOfItsOwn()
    {
        var warnings = HomeRepoScan.FormatWarnings("/h", new HomeScan([], ["/h/.claude/x"], Capped: true));

        Assert.Equal(
            [
                "pen: warning: the sandbox home's repo check couldn't look in these, so a repo there would be " +
                    "missed:\n  .claude/x",
                $"pen: warning: the sandbox home's repo check stopped after {HomeRepoScan.MaxEntries} entries, so " +
                    "it may have missed some",
            ],
            warnings.Select(warning => warning.Format(MessageLevel.Warning)));
    }

    [Fact]
    public void ARefusalOfListedSessions_ListsThemAsDetails_AndSaysWhatToDoInTheHint()
    {
        using var t = new TempDir();
        var runtime = t.Sub("runtime");
        var session = new SessionDir("pen-x-12345678", Path.Combine(runtime, "sessions", "aaaaaaaa"));
        var error = new PenException("refusing to clean while a session is running in this project:",
            details: [session.Container], hint: "exit them first");

        Assert.Equal(
            $"pen: error: refusing to clean while a session is running in this project:\n  {session.Container}\n" +
                "  hint: exit them first",
            error.Text());
        Assert.Equal(
            $"{ErrorLabel}refusing to clean while a session is running in this project:\n  {session.Container}\n" +
                "  hint: exit them first",
            OutputStyle.FormatMessage(MessageLevel.Error, error.Message, error.Details, error.Hint, color: true));
    }

    [Fact]
    public void ANestedRepoRefusal_ListsTheRepos_ThenItsAdvice_WithTheLastAsTheHint()
    {
        using var t = new TempDir();
        var repo = Git.Repo(t.Sub("repo"));
        Git.Run(repo, "init", "-q", "--bare", "libs/sub");

        var error = Assert.Throws<PenException>(() => RepoGuard.CheckAtStart(repo));

        Assert.Equal(
            $"pen: error: refusing to run in {repo}: it has other git repos inside it, whose config and hooks pen " +
                "can't protect:\n  libs/sub (a bare repo)\n  hint: pen serves a repo inside the project only as a " +
                "plain clone (a .git dir, with no submodules of its own) or a linked worktree of a repo outside the project: " +
                "run pen in each repo instead",
            error.Text());
    }

    [Fact]
    public void DescribingAPenException_KeepsItsDetailsAndHint_OnOneLine()
    {
        Assert.Equal("these failed: a; b (try again)",
            Out.Describe(new PenException("these failed:", details: ["a", "  b"], hint: "try again")));
        Assert.Equal("it failed: a", Out.Describe(new PenException("it failed", details: ["a"])));
        Assert.Equal("it failed", Out.Describe(new PenException("it failed", details: [])));
    }

    [Fact]
    public void ANewHeadline_KeepsTheExitCodeDetailsAndHint()
    {
        var reworded = new PenException("a", exitCode: 2, details: ["d"], hint: "h").WithHeadline("b");

        Assert.Equal(("b", 2, "h"), (reworded.Message, reworded.ExitCode, reworded.Hint));
        Assert.Equal(["d"], reworded.Details);
    }

    [Fact]
    public void TheTrustPromptsDockerfile_IsNestedUnderItsItem()
    {
        var request = new TrustRequest([], false, null, null,
            new LayerRequest.Unapproved("hash", "| FROM pen:latest\n| RUN true", "/r/copy"));

        Assert.Equal(
            [
                ".pen/Dockerfile (new or changed): sessions run in the image it builds, and its build steps can use " +
                    "everything in .pen/ except config.toml and reach the network directly, past the proxy.",
                "  The rest of what's being approved is in /r/copy until you answer, a copy made with this hash. " +
                    "Read that, not .pen/, which may have changed since.",
                "  | FROM pen:latest",
                "  | RUN true",
            ],
            request.FormatLines());
    }
}
