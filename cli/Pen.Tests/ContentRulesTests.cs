using System.Diagnostics;
using System.Text;
using Pen.GitFs;

namespace Pen.Tests;

public class ContentRulesTests
{
    private const string Todo = "rebase-merge/git-rebase-todo";

    /// <summary>A sequence editor that puts a break before everything in the todo.</summary>
    private const string BreakFirst = "sh -c 'printf \"break\\n\" | cat - \"$1\" >\"$1.t\" && mv \"$1.t\" \"$1\"' -";

    private static bool IsAllowed(string path, string content) =>
        ContentRules.IsAllowed(path, Encoding.UTF8.GetBytes(content), out _);

    /// <summary>
    /// A repo whose main and side branches both change f, so applying side's first commit to main conflicts.
    /// </summary>
    private static string ConflictingRepo(TempDir t)
    {
        var repo = Git.Repo(t.Sub("repo"));
        File.WriteAllText(Path.Combine(repo, "f"), "base\n");
        Git.Run(repo, "add", "f");
        Git.Run(repo, "commit", "-q", "-m", "base");
        Git.Run(repo, "checkout", "-q", "-b", "side");
        File.WriteAllText(Path.Combine(repo, "f"), "side\n");
        Git.Run(repo, "commit", "-q", "-a", "-m", "side one");
        File.WriteAllText(Path.Combine(repo, "g"), "g\n");
        Git.Run(repo, "add", "g");
        Git.Run(repo, "commit", "-q", "-m", "side two");
        Git.Run(repo, "checkout", "-q", "main");
        File.WriteAllText(Path.Combine(repo, "f"), "main\n");
        Git.Run(repo, "commit", "-q", "-a", "-m", "main");
        return repo;
    }

    /// <summary>Pauses a real operation of each kind, with the options that make git write the most state.</summary>
    private static void Pause(string repo, string how)
    {
        switch (how)
        {
            case "rebase-merge":
                Git.Run(repo, "checkout", "-q", "side");
                Git.Run(repo, "-c", $"sequence.editor={BreakFirst}",
                    "rebase", "-q", "-i", "-s", "ort", "-X", "patience", "main");
                break;
            case "rebase-apply":
                Git.Run(repo, "checkout", "-q", "side");
                Assert.Throws<InvalidOperationException>(() => Git.Run(repo, "rebase", "--apply", "main"));
                break;
            case "am":
                var patch = Path.Combine(repo, "..", "side.patch");
                File.WriteAllText(patch, Git.Run(repo, "format-patch", "-1", "--stdout", "side~1"));
                Assert.Throws<InvalidOperationException>(() => Git.Run(repo, "am", patch));
                break;
            case "cherry-pick":
                Assert.Throws<InvalidOperationException>(() =>
                    Git.Run(repo, "cherry-pick", "--strategy=ort", "-Xpatience", "side~1", "side"));
                break;
        }
    }

    [Theory]
    [InlineData("rebase-merge", "rebase-merge")]
    [InlineData("rebase-apply", "rebase-apply")]
    [InlineData("am", "rebase-apply")]
    [InlineData("cherry-pick", "sequencer")]
    public void EveryFileARealPausedOperationWritesIsAllowed(string how, string stateDir)
    {
        using var t = new TempDir();
        var repo = ConflictingRepo(t);
        Pause(repo, how);
        var gitDir = Path.Combine(repo, ".git");
        var files = Directory.GetFiles(Path.Combine(gitDir, stateDir), "*", SearchOption.AllDirectories)
            .Concat(Directory.GetFiles(gitDir))
            .Select(path => Path.GetRelativePath(gitDir, path).Replace('\\', '/'))
            .ToList();
        Assert.Contains(files, ContentRules.HasRule);
        foreach (var file in files)
        {
            var allowed = ContentRules.IsAllowed(file, File.ReadAllBytes(Path.Combine(gitDir, file)), out var refusal);
            Assert.True(allowed, $"{file}: {refusal}");
        }
    }

    [Fact]
    public void ExecLinesGitWritesForRebaseExecAreRefused()
    {
        using var t = new TempDir();
        var repo = ConflictingRepo(t);
        Git.Run(repo, "checkout", "-q", "side");
        Git.Run(repo, "-c", $"sequence.editor={BreakFirst}", "rebase", "-q", "-i", "--exec", "true", "main");
        var todo = File.ReadAllBytes(Path.Combine(repo, ".git", Todo));
        Assert.False(ContentRules.IsAllowed(Todo, todo, out var refusal));
        Assert.Contains("exec line", refusal);
    }

    [Theory]
    [InlineData("sha1", 40)]
    [InlineData("sha256", 64)]
    public void HeadAsGitWritesItIsAllowed(string objectFormat, int idLength)
    {
        using var t = new TempDir();
        var repo = t.Sub("repo");
        Directory.CreateDirectory(repo);
        Git.Run(repo, "init", "-q", $"--object-format={objectFormat}");
        Git.Run(repo, "commit", "-q", "--allow-empty", "-m", "one");
        var head = Path.Combine(repo, ".git", "HEAD");
        Assert.Equal("ref: refs/heads/main\n", File.ReadAllText(head));
        Assert.True(ContentRules.IsAllowed("HEAD", File.ReadAllBytes(head), out _));

        Git.Run(repo, "checkout", "-q", "--detach");
        Assert.Equal(idLength + 1, File.ReadAllBytes(head).Length);
        Assert.True(ContentRules.IsAllowed("HEAD", File.ReadAllBytes(head), out _));
    }

    [Theory]
    [InlineData(Todo)]
    [InlineData("rebase-merge/git-rebase-todo.backup")]
    [InlineData("rebase-merge/done")]
    [InlineData("sequencer/todo")]
    [InlineData("sequencer/done")]
    [InlineData("REBASE-MERGE/Done")] // the same file on a case-insensitive file system
    public void TodoFilesRefuseExecLines(string path)
    {
        Assert.True(ContentRules.HasRule(path));
        Assert.True(IsAllowed(path, "pick 1234567 one\n# x, exec <command> = run command\nbreak\n"));
        Assert.False(IsAllowed(path, "pick 1234567 one\nexec touch canary\n"));
        Assert.False(IsAllowed(path, "pick 1234567 one\n  x touch canary"));
        Assert.False(ContentRules.IsAllowed(path, "pick 1234567 one\nexec touch canary\n"u8, out var refusal));
        Assert.Equal("holds an exec line, which continuing the operation on the host would run there", refusal);
    }

    [Theory]
    [InlineData("ort\n", true)]
    [InlineData("recursive\n", true)]
    [InlineData("subtree\r\n", true)]
    [InlineData("ours", true)]
    [InlineData("", true)]
    [InlineData("x/../evil.sh\n", false)]
    [InlineData("evil\n", false)]
    [InlineData("ORT\n", false)]
    [InlineData(" ort\n", false)]
    [InlineData("ort\n\n", false)] // git drops one newline and would run "ort\n"
    [InlineData("ort\nevil\n", false)]
    [InlineData("\n\n", false)]
    public void StrategyFileHoldsOnlyAStockStrategy(string content, bool allowed) =>
        Assert.Equal(allowed, IsAllowed("rebase-merge/strategy", content));

    [Theory]
    [InlineData("[options]\n\tstrategy = ort\n\tgpg-sign = \n\tstrategy-option = patience\n", true)]
    [InlineData("[options]\n\tno-commit = true\n", true)]
    [InlineData("", true)]
    [InlineData("[options]\n\tstrategy = x/../evil.sh\n", false)]
    [InlineData("[options]\n\tstrategy = ort\n\tstrategy = evil\n", false)]
    [InlineData("[options]\n\tstrategy = \"x/../ev\\\nil.sh\"\n", false)]
    [InlineData("[options]\n\tstrategy = ort\u00a0\n", false)] // git runs git-merge-ort<NBSP>
    [InlineData("[options]\n\tstrategy-option = subtree=strategy/x\n", true)]
    [InlineData("[options]\n\tstrategy-option = x # strategy = evil\n", true)]
    [InlineData("[options]\n\tStrategy\t= evil\n", false)]
    [InlineData("[options]\n\tstrategy\n", false)]
    [InlineData("[options] strategy = evil\n", false)] // a key can follow a section header
    [InlineData("[options \"a=b\"] strategy = evil\n", false)]
    [InlineData("[options]\n\tstrategy-option = x\\\nstrategy = evil\n", false)] // a continued value to git, refused
    [InlineData("[options]\n\tstrategy-option\u00a0= strategy\n", false)] // odd lines are searched whole
    public void SequencerOptionsNameOnlyStockStrategies(string content, bool allowed) =>
        Assert.Equal(allowed, IsAllowed("sequencer/opts", content));

    [Fact]
    public void SequencerOptionsGitWritesForAStrategyOptionNamingStrategyAreAllowed()
    {
        using var t = new TempDir();
        var repo = ConflictingRepo(t);
        Assert.Throws<InvalidOperationException>(() =>
            Git.Run(repo, "cherry-pick", "-X", "subtree=strategy/x", "side~1", "side"));
        var opts = File.ReadAllBytes(Path.Combine(repo, ".git", "sequencer", "opts"));
        Assert.Contains("\tstrategy-option = subtree=strategy/x\n", Encoding.UTF8.GetString(opts));
        Assert.True(ContentRules.IsAllowed("sequencer/opts", opts, out var refusal), refusal);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("\n", true)]
    [InlineData(" \t\r\n", true)]
    [InlineData(" '--whitespace=fix' '-C2'\n", true)]
    [InlineData("'--whitespace=nowarn'\t'--whitespace=warn' '--whitespace=error' '--whitespace=error-all'", true)]
    [InlineData("'--whitespace=strip'  '-p1' '-C10' '--reject' '--ignore-space-change' '--ignore-whitespace'", true)]
    [InlineData("'--no-reject' '--no-ignore-space-change' '--no-ignore-whitespace'", true)]
    [InlineData("'--no-unsafe-paths'", false)]
    [InlineData("'--no-whitespace'", false)]
    [InlineData("'--no-C2'", false)]
    [InlineData("'--whi'\\''tespace=fix'", false)] // a quote git dequotes into the word
    [InlineData("'-'\\!'C2'", false)]
    [InlineData("'--build-fake-ancestor=/tmp/x'", false)]
    [InlineData("'--unsafe-paths'", false)]
    [InlineData("'--directory=../x'", false)]
    [InlineData("'--include=*'", false)]
    [InlineData("'--exclude=*'", false)]
    [InlineData("'--3way'", false)]
    [InlineData("'--whitespace=evil'", false)]
    [InlineData("'--whitespace='", false)]
    [InlineData("'-C'", false)]
    [InlineData("'-C-1'", false)]
    [InlineData("'-p1x'", false)]
    [InlineData("'-C١'", false)] // digits in another script
    [InlineData("'--reject'\0'--unsafe-paths'", false)]
    [InlineData("--reject\n", false)] // git can't dequote it
    [InlineData("'--reject'", true)]
    [InlineData("'--reject", false)]
    [InlineData("'--reject''--reject'", false)]
    [InlineData("'--reject' x", false)]
    [InlineData("'--reject'\u00a0'--reject'", false)] // git splits words at ASCII whitespace only
    [InlineData("\u00a0", false)] // git trims ASCII whitespace only
    [InlineData("\u000b", false)]
    public void ApplyOptionsAreOnesGitWrites(string content, bool allowed) =>
        Assert.Equal(allowed, IsAllowed("rebase-apply/apply-opt", content));

    [Theory]
    [InlineData("", new string[0])]
    [InlineData(" '-C2'\n", new[] { "-C2" })]
    [InlineData("'a b'\t \r'c'", new[] { "a b", "c" })]
    [InlineData("'a'\\''b'\\!'c'", new[] { "a'b!c" })]
    [InlineData("'a\"\\$x'", new[] { "a\"\\$x" })]
    [InlineData("''", new[] { "" })]
    public void ApplyOptionsAreReadAsGitDequotesThem(string content, string[] options)
    {
        Assert.True(ContentRules.TryReadApplyOptions(Encoding.UTF8.GetBytes(content), out var read));
        Assert.Equal(options, read);
    }

    [Theory]
    [InlineData("-C2")]
    [InlineData("'a'\\x'b'")] // only a quote or ! may be escaped
    [InlineData("'a'\\'")]
    [InlineData("'a'b")]
    [InlineData("'a' b")]
    [InlineData("'a")]
    public void ApplyOptionsGitCantDequoteAreNotRead(string content) =>
        Assert.False(ContentRules.TryReadApplyOptions(Encoding.UTF8.GetBytes(content), out _));

    [Theory]
    [InlineData("am", " '--whitespace=fix' '-C2'\n")]
    [InlineData("--whitespace=fix", " '--whitespace=fix'\n")]
    [InlineData("--ignore-whitespace", " '--ignore-whitespace'\n")]
    [InlineData("-C1", " '-C1'\n")]
    public void ApplyOptionsGitWritesForItsOwnCommandsAreAllowed(string option, string written)
    {
        using var t = new TempDir();
        var repo = ConflictingRepo(t);
        if (option == "am")
        {
            var patch = Path.Combine(repo, "..", "side.patch");
            File.WriteAllText(patch, Git.Run(repo, "format-patch", "-1", "--stdout", "side~1"));
            Assert.Throws<InvalidOperationException>(() => Git.Run(repo, "am", "--whitespace=fix", "-C2", patch));
        }
        else
        {
            Git.Run(repo, "checkout", "-q", "side");
            Assert.Throws<InvalidOperationException>(() => Git.Run(repo, "rebase", "--apply", option, "main"));
        }
        var applyOpt = File.ReadAllBytes(Path.Combine(repo, ".git", "rebase-apply", "apply-opt"));
        Assert.Equal(written, Encoding.UTF8.GetString(applyOpt));
        Assert.True(ContentRules.IsAllowed("rebase-apply/apply-opt", applyOpt, out var refusal), refusal);
    }

    [Theory]
    [InlineData("--no-reject")]
    [InlineData("--no-ignore-whitespace")]
    [InlineData("--no-ignore-space-change")]
    public void ApplyOptionsGitAmWritesForNegatedOptionsAreAllowed(string option)
    {
        using var t = new TempDir();
        var repo = ConflictingRepo(t);
        var patch = Path.Combine(repo, "..", "side.patch");
        File.WriteAllText(patch, Git.Run(repo, "format-patch", "-1", "--stdout", "side~1"));
        Assert.Throws<InvalidOperationException>(() => Git.Run(repo, "am", option, patch));
        var applyOpt = File.ReadAllBytes(Path.Combine(repo, ".git", "rebase-apply", "apply-opt"));
        Assert.Equal($" '{option}'\n", Encoding.UTF8.GetString(applyOpt));
        Assert.True(ContentRules.IsAllowed("rebase-apply/apply-opt", applyOpt, out var refusal), refusal);
    }

    [Theory]
    [InlineData("rebase-merge/head-name")]
    [InlineData("rebase-apply/head-name")]
    public void HeadNameIsARefNameOrDetached(string path)
    {
        Assert.True(IsAllowed(path, "refs/heads/main\n"));
        Assert.True(IsAllowed(path, "detached HEAD\n"));
        Assert.False(IsAllowed(path, "$(touch canary)\n"));
        Assert.False(IsAllowed(path, "main\n"));
    }

    [Theory]
    [InlineData("rebase-merge/msgnum")]
    [InlineData("rebase-merge/end")]
    [InlineData("rebase-merge/next")]
    [InlineData("rebase-merge/last")]
    [InlineData("rebase-apply/msgnum")]
    [InlineData("rebase-apply/end")]
    [InlineData("rebase-apply/next")]
    [InlineData("rebase-apply/last")]
    public void CountsAreDigits(string path)
    {
        Assert.True(IsAllowed(path, "12\n"));
        Assert.False(IsAllowed(path, "$(touch canary)\n"));
        Assert.False(IsAllowed(path, "1 2\n"));
    }

    [Theory]
    [InlineData("ref: refs/heads/main\n", true)]
    [InlineData("ref: refs/heads/feature/x\n", true)]
    [InlineData("ref: refs/heads/$(touch${IFS}x)\n", true)] // a legal ref name, which the prompt protects
    [InlineData("0123456789abcdef0123456789abcdef01234567\n", true)]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef\n", true)]
    [InlineData("ref: refs/heads/main", false)]
    [InlineData("ref: refs/heads/main\n\n", false)]
    [InlineData("ref: refs/heads/main\r\n", false)]
    [InlineData("ref:refs/heads/main\n", false)]
    [InlineData("ref: main\n", false)]
    [InlineData("ref: HEAD\n", false)]
    [InlineData("ref: refs/heads/$(touch canary)\n", false)]
    [InlineData("ref: refs/heads/a..b\n", false)]
    [InlineData("0123456789abcdef0123456789abcdef01234567", false)]
    [InlineData("0123456789ABCDEF0123456789ABCDEF01234567\n", false)]
    [InlineData("0123456789abcdef0123456789abcdef0123456\n", false)]
    [InlineData("0123456789abcdef0123456789abcdef012345678\n", false)]
    [InlineData("0123456789abcdef0123456789abcdef0123456g\n", false)]
    [InlineData("$(touch canary)\n", false)]
    [InlineData("\n", false)]
    [InlineData("", false)]
    public void HeadIsARefOrAnObjectId(string content, bool allowed)
    {
        Assert.Equal(allowed, IsAllowed("HEAD", content));
        Assert.Equal(allowed, IsAllowed("head", content)); // HEAD on a case-insensitive file system
    }

    [Theory]
    [InlineData("ORIG_HEAD")]
    [InlineData("FETCH_HEAD")]
    [InlineData("logs/HEAD")]
    [InlineData("refs/heads/main")]
    [InlineData("HEAD.lock")]
    [InlineData("rebase-merge/message")]
    [InlineData("rebase-merge/strategy_opts")]
    [InlineData("rebase-apply/0001")]
    [InlineData("sequencer/head")]
    [InlineData("modules/sub/HEAD")] // a module's git dir is checked with paths relative to it
    public void OtherFilesHaveNoRule(string path)
    {
        Assert.False(ContentRules.HasRule(path));
        Assert.True(IsAllowed(path, "exec $(touch canary)\n"));
    }

    // What git 2.56 does with each is in the comment on ContentRules.ExecLines: these are the lines it runs, and the
    // ones it doesn't.
    [Theory]
    [InlineData("exec touch f", "exec touch f")]
    [InlineData("x touch f", "x touch f")]
    [InlineData("exec\ttouch f", "exec\ttouch f")]
    [InlineData("x\ttouch f", "x\ttouch f")]
    [InlineData("   \t x touch f", "x touch f")]
    [InlineData("exec touch f\r", "exec touch f")]
    [InlineData("exec touch f # x", "exec touch f # x")]
    [InlineData("exec", "exec")]
    [InlineData("x", "x")]
    [InlineData("exec\r", "exec")]
    [InlineData("x\0", "x\0")]
    [InlineData("# exec touch f", null)]
    [InlineData("#exec touch f", null)]
    [InlineData("pick --exec touch f", null)]
    [InlineData("pick abc123 exec touch f", null)]
    [InlineData("EXEC touch f", null)]
    [InlineData("X touch f", null)]
    [InlineData("execute touch f", null)]
    [InlineData("xtouch f", null)]
    [InlineData("\u000bexec touch f", null)]
    [InlineData("noop\rexec touch f", null)]
    public void ExecLinesMatchHowGitParsesThem(string line, string? listed)
    {
        Assert.Equal(listed == null ? [] : [listed], ContentRules.ExecLines($"pick abc one\n{line}\npick def two\n"));
        Assert.Equal(listed == null ? [] : [listed], ContentRules.ExecLines(line)); // with no newline after it
    }

    [Theory]
    [InlineData("[options]\n\tstrategy = x/../evil.sh\n", "strategy = x/../evil.sh")]
    [InlineData("[OPTIONS] STRATEGY = x/../evil.sh\n", "[OPTIONS] STRATEGY = x/../evil.sh")]
    [InlineData("[options]\n\tstrategy = \"x/../ev\\\nil.sh\"\n", "strategy = \"x/../ev\\")]
    [InlineData("[options]\n\tStrategy=evil\n", "Strategy=evil")]
    [InlineData("[options]\n\tstrategy = ort\\\nx\n", "strategy = ort\\")]
    [InlineData("[options]\n\tstrategy = ort\u00a0\n", "strategy = ort\u00a0")] // git's whitespace is ASCII only
    [InlineData("[options]\n\tstrategy = ort\u3000\n", "strategy = ort\u3000")]
    [InlineData("[options]\n\tstrategy = ort\u0085\n", "strategy = ort\u0085")]
    [InlineData("[options]\n\tstrategy = ort\v\n", "strategy = ort\v")]
    [InlineData("[options]\n\tstrategy = ort\f\n", "strategy = ort\f")]
    [InlineData("[options]\n\tstrategy\u00a0= ort\n", "strategy\u00a0= ort")]
    [InlineData("[options]\n\u00a0strategy = ort\n", "\u00a0strategy = ort")]
    public void SequencerOptionsNamingAnotherStrategyAreFound(string opts, string line) =>
        Assert.Equal([line], ContentRules.StrategyLines(opts));

    [Theory]
    [InlineData("[options]\n\tno-commit = true\n")]
    [InlineData("[options]\n\tstrategy = ort\n\tstrategy-option = theirs\n")]
    [InlineData("[options]\n\tstrategy = ours\n")]
    public void SequencerOptionsGitWritesAreQuiet(string opts) => Assert.Empty(ContentRules.StrategyLines(opts));

    [Theory]
    [InlineData("1\n", true)]
    [InlineData("12345\n", true)]
    [InlineData("7", true)]
    [InlineData("", true)]
    [InlineData("-1\n", false)]
    [InlineData("1 2\n", false)]
    [InlineData("١\n", false)] // digits in another script aren't what git writes
    [InlineData("$(x)\n", false)]
    [InlineData("`x`\n", false)]
    [InlineData("${x}\n", false)]
    [InlineData("1\0$(x)\n", false)]
    public void CountsAreWhatGitWrites(string content, bool valid) =>
        Assert.Equal(valid, ContentRules.IsCount(Encoding.UTF8.GetBytes(content)));

    [Theory]
    [InlineData("detached HEAD\n", true)]
    [InlineData("refs/heads/main\n", true)]
    [InlineData("refs/heads/feature/x\n", true)]
    [InlineData("refs/heads/ünï\n", true)]
    [InlineData("refs/heads/$(touch${IFS}x)\n", true)] // a legal ref name, which the prompt protects
    [InlineData("", true)]
    [InlineData("$(touch canary)\n", false)]
    [InlineData("refs/heads/$(touch canary)\n", false)] // spaces aren't legal in one
    [InlineData("main\n", false)]
    [InlineData("refs/heads/a\nrefs/heads/b\n", false)]
    [InlineData("detached HEAD $(x)\n", false)]
    public void HeadNamesAreWhatGitWrites(string content, bool valid) =>
        Assert.Equal(valid, ContentRules.IsHeadName(Encoding.UTF8.GetBytes(content)));

    [Theory]
    [InlineData("refs/heads/main")]
    [InlineData("refs/heads/a.b")]
    [InlineData("refs/heads/a.lock")]
    [InlineData("refs/heads/a.lock/b")]
    [InlineData("refs/heads/.a")]
    [InlineData("refs/heads/a/.b")]
    [InlineData("refs/heads/a..b")]
    [InlineData("refs/heads/a.")]
    [InlineData("refs/heads/a@{b")]
    [InlineData("refs/heads/@")]
    [InlineData("refs//heads")]
    [InlineData("refs/heads/")]
    [InlineData("/refs/heads")]
    [InlineData("refs")]
    [InlineData("@")]
    [InlineData("refs/heads/a b")]
    [InlineData("refs/heads/a\tb")]
    [InlineData("refs/heads/a~b")]
    [InlineData("refs/heads/a^b")]
    [InlineData("refs/heads/a:b")]
    [InlineData("refs/heads/a?b")]
    [InlineData("refs/heads/a*b")]
    [InlineData("refs/heads/a[b")]
    [InlineData("refs/heads/a]b")]
    [InlineData("refs/heads/a\\b")]
    [InlineData("refs/heads/a\u007fb")]
    [InlineData("refs/heads/$(x)")]
    [InlineData("refs/heads/`x`")]
    [InlineData("refs/heads/a;b|c&d")]
    [InlineData("refs/heads/a{b}")]
    [InlineData("refs/heads/ü")]
    public void RefNamesAgreeWithGit(string name)
    {
        var psi = new ProcessStartInfo("git", ["check-ref-format", name])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        var byGit = Process.RunAndCaptureText(psi).ExitStatus.ExitCode == 0;
        var latin1 = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(name));
        Assert.Equal(byGit, ContentRules.IsRefName(latin1));
    }
}
