using System.Text.RegularExpressions;

namespace Pen.Tests;

public class CliTests
{
    private static CliInvocation P(params string[] args) => CommandParser.Parse(args, () => null, RecipeCatalog.Embedded);

    /// <summary>Parses <paramref name="args"/>, which must ask to run a command or a shell.</summary>
    private static RunInvocation R(params string[] args) => Assert.IsType<RunInvocation>(P(args));

    /// <summary>Parses <paramref name="args"/>, which must ask for help or the version, and renders it.</summary>
    internal static string Render(params string[] args)
    {
        var c = Assert.IsType<BuiltinInvocation>(P(args));
        var output = new StringWriter();
        Assert.Equal(0, CommandTree.InvokeBuiltin(c.ParseResult, output));
        return output.ToString();
    }

    /// <summary>Parses <paramref name="args"/>, which must be a usage error.</summary>
    internal static PenException Refused(params string[] args)
    {
        var e = Assert.Throws<PenException>(() => P(args));
        Assert.Equal(2, e.ExitCode);
        return e;
    }

    /// <summary>Gets the usage error <paramref name="args"/> are refused with: its message and hint.</summary>
    private static (string Message, string? Hint) Usage(params string[] args)
    {
        var e = Refused(args);
        return (e.Message, e.Hint);
    }

    [Fact]
    public void AnIOExceptionNothingHandledIsOneCleanLine_AndBugsStillThrow()
    {
        Assert.Equal(0, Program.RunGuarded(() => 0));
        Assert.Equal(1, Program.RunGuarded(() => throw new IOException("IO_SharingViolation_NoFileName")));
        Assert.Equal(1, Program.RunGuarded(() => throw new PathTooLongException("IO_PathTooLong")));
        Assert.Equal(3, Program.RunGuarded(() => throw new PenException("refused", 3)));
        Assert.Throws<InvalidOperationException>(() => Program.RunGuarded(() => throw new InvalidOperationException()));

        var message = Program.DescribeFileFailure(new PathTooLongException("IO_PathTooLong"));
        Assert.StartsWith("a file operation failed (PathTooLongException)", message);
        Assert.DoesNotContain("IO_PathTooLong", message);
        var text = new PenException(message, 1, hint: Program.FileFailureHint).Text();
        Assert.EndsWith($"\n  hint: {Program.FileFailureHint}", text);
    }

    [Fact]
    public void TrustTakesYesOrList()
    {
        Assert.Equal(new TrustInvocation(TrustMode.Review), P("trust"));
        Assert.Equal(new TrustInvocation(TrustMode.ApproveAll), P("trust", "--yes"));
        Assert.Equal(new TrustInvocation(TrustMode.ApproveAll), P("trust", "-y"));
        Assert.Equal(new TrustInvocation(TrustMode.List), P("trust", "--list"));
        Assert.StartsWith("--yes and --list don't go together", Refused("trust", "--yes", "--list").Message);
        Assert.StartsWith("unexpected argument \"-n\"", Refused("trust", "-n").Message);
        Assert.IsType<RunInvocation>(P("run", "trust"));
        Assert.Contains("trust", Render("--help"));
        Assert.Contains("-y, --yes", Render("trust", "--help"));
    }

    [Fact]
    public void NoArgumentsIsAShell()
    {
        var c = R();
        Assert.Empty(c.Command);
        Assert.Empty(R("--").Command);
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("codex", "exec", "hi")]
    [InlineData("make", "-k")]
    [InlineData("bash", "-c", "echo run")]
    [InlineData("RUN", "x")]
    [InlineData("LS")]
    [InlineData("")]
    [InlineData("claude", "allow", "x.com")]
    public void AnythingElseIsTheCommandToRun(params string[] args)
    {
        var c = R(args);
        Assert.Equal(args, c.Command);
    }

    [Fact]
    public void RunPassesTheRestThrough_EvenASubcommandName()
    {
        var c = R("run", "upgrade", "--clean");
        Assert.Equal(["upgrade", "--clean"], c.Command);
    }

    [Fact]
    public void RunCleanRunsCleanInTheSandbox()
    {
        var c = R("run", "clean");
        Assert.Equal(["clean"], c.Command);
    }

    [Fact]
    public void ACommandNamedLikeAReservedSubcommandNeedsRun()
    {
        Assert.IsType<ToolsInvocation>(P("tools"));
        Assert.IsType<PsInvocation>(P("ls"));
        Assert.Equal(["tools"], R("run", "tools").Command);
        Assert.Equal(["ls", "-la"], R("run", "ls", "-la").Command);
        Assert.IsType<RunInvocation>(P("run", "ls"));
        Assert.Equal(["ps"], R("run", "ps").Command);
        Assert.IsType<HomeInvocation>(P("home"));
        Assert.Equal(["home"], R("run", "home").Command);
        Assert.Equal(["home", "--help"], R("run", "home", "--help").Command);
        Assert.Equal(["home"], R("--docker", "run", "home").Command);
        Assert.Equal(["home", "reset", ".bashrc"], R("run", "home", "reset", ".bashrc").Command);
        Assert.Equal(["home", "--explain"], R("run", "home", "--explain").Command);
        Assert.Equal(["HOME"], R("HOME").Command);
        Assert.IsType<WorktreeListInvocation>(P("worktree", "list"));
        Assert.Equal(["worktree", "list"], R("run", "worktree", "list").Command);
        Assert.Equal(["worktree"], R("run", "worktree").Command);
        Assert.Equal(["worktree", "--help"], R("run", "worktree", "--help").Command);
        Assert.Equal(["worktree", "add", "x"], R("-d", "run", "worktree", "add", "x").Command);
        Assert.Equal(["worktree", "remove", "x"], R("run", "worktree", "remove", "x").Command);
        Assert.Equal(["worktree", "rm", "x"], R("run", "worktree", "rm", "x").Command);
        Assert.IsType<PsInvocation>(P("list"));
        Assert.Equal(["list"], R("run", "list").Command);
        Assert.Equal(["Worktree", "list"], R("Worktree", "list").Command);
    }

    [Fact]
    public void WorktreeNeedsASubcommand_AndListTakesNothingElse()
    {
        Assert.Equal(
            ("missing the subcommand (list, add or remove)", "Run 'pen worktree --help' for usage."),
            Usage("worktree"));
        Assert.Equal(("unexpected argument \"prune\"", "Run 'pen worktree --help' for usage."),
            Usage("worktree", "prune"));
        Assert.Equal(
            ("unexpected argument \"--all\"", "Run 'pen worktree list --help' for usage."),
            Usage("worktree", "list", "--all"));
        Assert.Equal(
            ("--port goes only with a command to run, not pen worktree list", "Run 'pen --help' for usage."),
            Usage("--port", "3000", "worktree", "list"));
        Assert.Equal("--docker goes only with a command to run, not pen worktree",
            Refused("-d", "worktree").Message);
        Assert.Equal(2, Refused("worktree", "list", "x").ExitCode);
    }

    [Theory]
    [InlineData(new[] { "../wt" }, "../wt", null, false, null)]
    [InlineData(new[] { "../wt", "origin/main" }, "../wt", null, false, "origin/main")]
    [InlineData(new[] { "-b", "x", "../wt", "origin/main" }, "../wt", "x", false, "origin/main")]
    [InlineData(new[] { "../wt", "-b", "x" }, "../wt", "x", false, null)]
    [InlineData(new[] { "--detach", "../wt", "v1.0" }, "../wt", null, true, "v1.0")]
    [InlineData(new[] { "../wt", "--detach" }, "../wt", null, true, null)]
    [InlineData(new[] { "-b", "a=b", "/tmp/x y" }, "/tmp/x y", "a=b", false, null)]
    public void WorktreeAddTakesAPath_ABranchOrDetach_AndACommit(
        string[] args, string path, string? branch, bool detach, string? commitIsh) =>
        Assert.Equal(new WorktreeAddInvocation(path, branch, detach, commitIsh),
            Assert.IsType<WorktreeAddInvocation>(P(["worktree", "add", .. args])));

    [Theory]
    [InlineData("missing the path", "worktree", "add")]
    [InlineData("missing the path", "worktree", "add", "--detach")]
    [InlineData("-b: missing the branch", "worktree", "add", "../wt", "-b")]
    [InlineData("-b and --detach don't go together", "worktree", "add", "-b", "x", "--detach", "../wt")]
    [InlineData("unknown option \"--force\"", "worktree", "add", "--force", "../wt")]
    [InlineData("unknown option \"-B\"", "worktree", "add", "../wt", "-B")]
    [InlineData("unknown option \"--orphan\"", "worktree", "add", "../wt", "--orphan")]
    [InlineData("unknown option \"-x\"", "worktree", "add", "../wt", "--", "-x")]
    [InlineData("-b: a branch name can't start with -: \"--x\"", "worktree", "add", "-b=--x", "../wt")]
    [InlineData("unexpected argument \"c\"", "worktree", "add", "a", "b", "c")]
    [InlineData("--docker goes only with a command to run, not pen worktree add", "-d", "worktree", "add", "../wt")]
    public void WorktreeAddRefusesWhatItDoesntTake(string message, params string[] args) =>
        Assert.Equal(message, Refused(args).Message);

    [Theory]
    [InlineData(new[] { "../wt" }, "../wt", false)]
    [InlineData(new[] { "--force", "../wt" }, "../wt", true)]
    [InlineData(new[] { "../wt", "--force" }, "../wt", true)]
    [InlineData(new[] { "/tmp/x y" }, "/tmp/x y", false)]
    public void WorktreeRemoveTakesAPath_AndForce(string[] args, string path, bool force) =>
        Assert.Equal(new WorktreeRemoveInvocation(path, force),
            Assert.IsType<WorktreeRemoveInvocation>(P(["worktree", "remove", .. args])));

    [Theory]
    [InlineData("missing the path", "worktree", "remove")]
    [InlineData("missing the path", "worktree", "remove", "--force")]
    [InlineData("unknown option \"-f\"", "worktree", "remove", "-f")]
    [InlineData("unknown option \"-x\"", "worktree", "remove", "--", "-x")]
    [InlineData("unexpected argument \"b\"", "worktree", "remove", "a", "b")]
    [InlineData("--docker goes only with a command to run, not pen worktree remove", "-d", "worktree", "remove", "a")]
    public void WorktreeRemoveRefusesWhatItDoesntTake(string message, params string[] args) =>
        Assert.Equal(message, Refused(args).Message);

    [Fact]
    public void CompletionPrintsAShellsScript_AndNeedsTheShell()
    {
        Assert.Equal(new CompletionScriptInvocation(CompletionShell.Bash), P("completion", "bash"));
        Assert.Equal(new CompletionScriptInvocation(CompletionShell.Zsh), P("completion", "zsh"));
        Assert.Equal(new CompletionScriptInvocation(CompletionShell.Fish), P("completion", "fish"));
        Assert.Equal(("missing the shell (bash, zsh or fish)", "Run 'pen completion --help' for usage."),
            Usage("completion"));
        Assert.Equal(("unexpected argument \"powershell\"", "Run 'pen completion --help' for usage."),
            Usage("completion", "powershell"));
        Assert.Equal(("unexpected argument \"x\"", "Run 'pen completion bash --help' for usage."),
            Usage("completion", "bash", "x"));
        Assert.Equal("--docker goes only with a command to run, not pen completion bash",
            Refused("-d", "completion", "bash").Message);
        Assert.Equal(["completion", "bash"], R("run", "completion", "bash").Command);
    }

    [Theory]
    [InlineData]
    [InlineData("")]
    [InlineData("claude", "")]
    [InlineData("--")]
    [InlineData("--", "--", "")]
    [InlineData("--help")]
    [InlineData("--help", "")]
    [InlineData("--version")]
    [InlineData("--version", "x")]
    [InlineData("--help=x")]
    [InlineData("-h:x", "--version=")]
    [InlineData("--docker=false", "--port=", "--tool")]
    [InlineData("allow", "--nope", "@file", "[suggest]")]
    [InlineData("pen", "completion", "query", "--", "x")]
    [InlineData("a b", "$(id)", "é\n\tb")]
    public void CompletionQueryTakesEveryWordAfterTheDashExactly(params string[] words) =>
        Assert.Equal(words, Assert.IsType<CompletionQueryInvocation>(P(["completion", "query", "--", .. words])).Words);

    [Fact]
    public void CompletionsHelpHasTheLineForEachShell_AndNotTheQuery()
    {
        var help = Render("completion", "--help");
        Assert.Contains("source /dev/stdin <<< \"$(pen completion bash)\"", help);
        Assert.Contains("source <(pen completion zsh)", help);
        Assert.Contains("pen completion fish | source", help);
        Assert.DoesNotContain("query", help);
    }

    [Fact]
    public void RunAcceptsADoubleDash()
    {
        Assert.Equal(["-x"], R("run", "--", "-x").Command);
        Assert.Equal(["ls"], R("--", "ls").Command);
        var dashed = R("run", "--", "--docker");
        Assert.Equal(["--docker"], dashed.Command);
        Assert.False(dashed.Docker);
        Assert.Equal(["--docker"], R("--", "--docker").Command);
        Assert.Equal(["a", "--", "b"], R("run", "--", "a", "--", "b").Command);
        Assert.Equal(["a", "--", "b"], R("--", "a", "--", "b").Command);
        Assert.Equal(["run", "x"], R("run", "--", "run", "x").Command);
    }

    [Fact]
    public void AfterRunAnyOtherDashArgumentIsTheCommand()
    {
        Assert.Equal(["-x"], R("run", "-x").Command);
        Assert.Equal(["--version"], R("run", "--version").Command);
        Assert.Equal(["--dockr", "x"], R("run", "--dockr", "x").Command);
    }

    [Theory]
    [InlineData("run")]
    [InlineData("run", "--")]
    [InlineData("run", "--docker")]
    [InlineData("run", "-d", "-p", "80")]
    public void RunNeedsACommand(params string[] args) =>
        Assert.Equal(("missing the command to run", "Run 'pen run --help' for usage."), Usage(args));

    [Theory]
    [InlineData(typeof(ListBlockedInvocation), "allow")]
    [InlineData(typeof(ListDeniedInvocation), "deny")]
    [InlineData(typeof(SignInvocation), "sign")]
    [InlineData(typeof(SignInvocation), "sign", "origin/main")]
    [InlineData(typeof(CleanInvocation), "clean")]
    [InlineData(typeof(PsInvocation), "ps")]
    [InlineData(typeof(PsInvocation), "ls")]
    [InlineData(typeof(PsInvocation), "list")]
    [InlineData(typeof(HomeInvocation), "home")]
    [InlineData(typeof(HomeInvocation), "home", "--explain")]
    [InlineData(typeof(HomeResetInvocation), "home", "reset", ".bashrc")]
    [InlineData(typeof(WorktreeListInvocation), "worktree", "list")]
    [InlineData(typeof(WorktreeListInvocation), "worktree", "ls")]
    [InlineData(typeof(WorktreeAddInvocation), "worktree", "add", "../wt")]
    [InlineData(typeof(WorktreeRemoveInvocation), "worktree", "remove", "../wt")]
    [InlineData(typeof(WorktreeRemoveInvocation), "worktree", "rm", "../wt")]
    [InlineData(typeof(ToolsInvocation), "tools")]
    [InlineData(typeof(InitInvocation), "init")]
    [InlineData(typeof(CompletionScriptInvocation), "completion", "bash")]
    [InlineData(typeof(CompletionQueryInvocation), "completion", "query")]
    public void SubcommandsAreRecognized(Type kind, params string[] args)
    {
        var c = P(args);
        Assert.IsType(kind, c);
        if (c is SignInvocation sign)
            Assert.Equal(args.ElementAtOrDefault(1), sign.Base);
    }

    [Fact]
    public void AllowTakesDomainsAndGlobal_Lowercased_WithoutDuplicates()
    {
        var c = Assert.IsType<AllowDomainsInvocation>(P("allow", "Example.com", "--global", ".foo.io", "example.com"));
        Assert.True(c.Global);
        Assert.Equal(["example.com", ".foo.io"], c.Domains);
        Assert.False(Assert.IsType<AllowDomainsInvocation>(P("allow", "a.io")).Global);
        Assert.True(Assert.IsType<AllowDomainsInvocation>(P("allow", "-g", "a.io")).Global);
    }

    [Fact]
    public void DenyTakesDomainsAndGlobal_Lowercased_WithoutDuplicates()
    {
        var c = Assert.IsType<DenyDomainsInvocation>(P("deny", "Gist.GitHub.com", "--global", ".foo.io", "gist.github.com"));
        Assert.True(c.Global);
        Assert.Equal(["gist.github.com", ".foo.io"], c.Domains);
        Assert.False(Assert.IsType<DenyDomainsInvocation>(P("deny", "a.io")).Global);
        Assert.True(Assert.IsType<DenyDomainsInvocation>(P("deny", "-g", "a.io")).Global);
        Assert.IsType<ListDeniedInvocation>(P("deny"));
    }

    [Fact]
    public void AllowTakesTheStar_DenyRefusesIt()
    {
        Assert.Equal(["*", "a.io"], Assert.IsType<AllowDomainsInvocation>(P("allow", "*", "a.io")).Domains);
        Assert.True(Assert.IsType<AllowDomainsInvocation>(P("allow", "--global", "*")).Global);
        var e = Assert.Throws<PenException>(() => P("deny", "a.io", "*"));
        Assert.Equal(2, e.ExitCode);
        Assert.StartsWith("\"*\" would block everything; remove the allow entries instead", e.Message);
    }

    [Theory]
    [InlineData("allow", "**")]
    [InlineData("allow", "*.example.com")]
    [InlineData("allow", ".")]
    [InlineData("deny", ".com")]
    [InlineData("deny", "*.example.com")]
    [InlineData("deny", "1.2.3.4")]
    public void OnlyTheExactStarIsntADomain(string command, string arg)
    {
        var e = Assert.Throws<PenException>(() => P(command, arg));
        Assert.StartsWith($"\"{arg}\" isn't a domain", e.Message);
    }

    [Theory]
    [InlineData("allow", "LICENSE", "license", "did your shell expand *? quote it: pen allow '*'")]
    [InlineData("deny", "Makefile", "makefile", "did your shell expand *? pen deny takes domains, not '*'")]
    public void ANonDomainNamingAnEntryHere_GetsTheGlobAdvice(string command, string entry, string arg, string advice)
    {
        using var t = new TempDir();
        var dir = t.Sub("cwd");
        File.WriteAllText(Path.Combine(dir, entry), "");
        var e = Assert.Throws<PenException>(() => CommandParser.Parse([command, arg], () => dir, RecipeCatalog.Embedded));
        Assert.StartsWith($"\"{arg}\" isn't a domain", e.Message);
        Assert.Contains("; " + advice, e.Message);
    }

    [Fact]
    public void ANonDomainNamingNoEntryHere_GetsNoGlobAdvice()
    {
        using var t = new TempDir();
        var dir = t.Sub("cwd");
        File.WriteAllText(Path.Combine(dir, "LICENSE"), "");
        var e = Assert.Throws<PenException>(() => CommandParser.Parse(["allow", "other"], () => dir, RecipeCatalog.Embedded));
        Assert.DoesNotContain("expand", e.Message);
        e = Assert.Throws<PenException>(() => CommandParser.Parse(["allow", "license"], () => null, RecipeCatalog.Embedded));
        Assert.DoesNotContain("expand", e.Message);
    }

    [Theory]
    [InlineData("deny", "--global")]
    [InlineData("deny", "--defaults")]
    [InlineData("deny", "--globl", "a.io")]
    public void BadDenyArgumentsAreUsageErrors_WordedForDeny(params string[] args)
    {
        var e = Refused(args);
        Assert.DoesNotContain("allow", e.Message);
        Assert.Equal("Run 'pen deny --help' for usage.", e.Hint);
    }

    [Fact]
    public void GlobalNeedsDomains_AndDefaultsTakesNothingElse()
    {
        Assert.StartsWith("--global: missing the domains to allow", Refused("allow", "--global").Message);
        Assert.StartsWith("--global: missing the domains to deny", Refused("deny", "-g").Message);
        Assert.StartsWith("--defaults takes nothing else", Refused("allow", "--defaults", "--global").Message);
        Assert.StartsWith("--defaults takes nothing else",
            Refused("allow", "--defaults", "--defaults").Message);
        Assert.StartsWith("unknown option \"--globl\"", Refused("allow", "--globl", "a.io").Message);
        Assert.StartsWith("unknown option \"--docker\"", Refused("allow", "a.io", "--docker").Message);
        Assert.StartsWith("unknown option \"--global\"", Refused("allow", "--", "--global").Message);
    }

    [Theory]
    [InlineData("tools", "tools", "x")]
    [InlineData("ps", "ls", "x")]
    [InlineData("ps", "ps", "-a")]
    [InlineData("ps", "ps", "all")]
    [InlineData("home", "home", "x")]
    [InlineData("worktree", "worktree", "x")]
    [InlineData("worktree list", "worktree", "list", "x")]
    [InlineData("init", "init", "--force")]
    [InlineData("upgrade", "upgrade", "--clean")]
    [InlineData("upgrade", "upgrade", "--no-cache", "--cleen")]
    [InlineData("clean", "clean", "now")]
    [InlineData("clean", "clean", "--stale", "all")]
    [InlineData("sign", "sign", "a", "b")]
    [InlineData("trust", "trust", "--yes", "--list", "x")]
    public void AnUnexpectedArgumentIsNamed_WithTheSubcommandsHelp(string help, params string[] args) =>
        Assert.Equal(($"unexpected argument \"{args[^1]}\"", $"Run 'pen {help} --help' for usage."),
            Usage(args));

    [Theory]
    [InlineData("unknown option \"--force\"", "sign", "--force")]
    [InlineData("unknown option \"-x\"", "sign", "--", "-x")]
    public void SignsBaseCantLookLikeAnOption(string message, params string[] args) =>
        Assert.StartsWith(message, Refused(args).Message);

    [Theory]
    [InlineData("--docker", "--docker=false", "claude")]
    [InlineData("--docker", "--docker=", "claude")]
    [InlineData("--docker", "-d:x", "claude")]
    [InlineData("--docker", "run", "--docker=1", "claude")]
    [InlineData("--global", "allow", "--global=x", "a.com")]
    [InlineData("--global", "allow", "-g:x", "a.com")]
    [InlineData("--global", "deny", "-g=x", "a.com")]
    [InlineData("--defaults", "allow", "--defaults=1")]
    [InlineData("--yes", "trust", "--yes=no")]
    [InlineData("--list", "trust", "--list:all")]
    [InlineData("--no-cache", "upgrade", "--no-cache=1")]
    [InlineData("--stale", "clean", "--stale=1")]
    public void AnOnOrOffOptionTakesNoValue(string name, params string[] args) =>
        Assert.Equal($"{name} takes no value", Refused(args).Message);

    [Theory]
    [InlineData("--help", "--help=1")]
    [InlineData("--help", "-h:x")]
    [InlineData("--help", "-h:-x")]
    [InlineData("--help", "--help:")]
    [InlineData("--help", "allow", "--help=1")]
    [InlineData("--help", "--docker", "-h=")]
    [InlineData("--help", "allow", "bad", "--help:x")]
    [InlineData("--version", "--version:")]
    [InlineData("--version", "--version=1")]
    [InlineData("--version", "-d", "--version:x")]
    public void HelpAndVersionTakeNoValue(string name, params string[] args) =>
        Assert.Equal($"{name} takes no value", Refused(args).Message);

    [Fact]
    public void HelpAndVersionValuesAfterTheCommandBoundaryAreTheCommands()
    {
        Assert.Equal(["claude", "--help=1"], R("claude", "--help=1").Command);
        Assert.Equal(["x", "-h:y"], R("run", "x", "-h:y").Command);
        Assert.Equal(["x", "--version:"], R("x", "--version:").Command);
        Assert.Equal(["x", "-h:y"], R("--docker", "run", "x", "--", "-h:y").Command.Where(a => a != "--").ToList());
    }

    [Fact]
    public void AnOnOrOffOptionDoesntTakeTheNextArgument()
    {
        var c = R("-d", "false", "claude");
        Assert.True(c.Docker);
        Assert.Equal(["false", "claude"], c.Command);
        Assert.Equal(["true"], R("--docker", "true").Command);
        Assert.StartsWith("\"true\" isn't a domain", Refused("allow", "-g", "true").Message);
    }

    [Theory]
    [InlineData("run", "run", "--help")]
    [InlineData("run", "run", "-h")]
    [InlineData("attach", "attach", "--help")]
    [InlineData("attach", "attach", "--session", "x", "-h")]
    [InlineData("upgrade", "upgrade", "--help")]
    [InlineData("upgrade", "upgrade", "--no-cache", "-h")]
    [InlineData("allow", "allow", "--help")]
    [InlineData("allow", "allow", "example.com", "--help")]
    [InlineData("allow", "allow", "--defaults", "--help")]
    [InlineData("allow", "allow", "bad", "--help")]
    [InlineData("deny", "deny", "--help")]
    [InlineData("deny", "deny", "a.io", "-h")]
    [InlineData("sign", "sign", "--help")]
    [InlineData("clean", "clean", "-h")]
    [InlineData("ps", "ps", "--help")]
    [InlineData("ps", "ls", "--help")]
    [InlineData("home", "home", "-h")]
    [InlineData("worktree", "worktree", "--help")]
    [InlineData("worktree list", "worktree", "list", "-h")]
    [InlineData("worktree list", "-h", "worktree", "list")]
    [InlineData("worktree add", "worktree", "add", "--help")]
    [InlineData("worktree add", "worktree", "add", "../wt", "-b", "x", "-h")]
    [InlineData("worktree remove", "worktree", "remove", "--help")]
    [InlineData("worktree remove", "worktree", "rm", "--help")]
    [InlineData("worktree list", "worktree", "ls", "-h")]
    [InlineData("ps", "list", "--help")]
    [InlineData("worktree remove", "worktree", "remove", "../wt", "--force", "-h")]
    [InlineData("init", "init", "-h")]
    [InlineData("clean", "clean", "--stale", "--help")]
    [InlineData("trust", "trust", "--yes", "--list", "--help")]
    [InlineData("tools", "tools", "-h")]
    [InlineData("completion", "completion", "-h")]
    [InlineData("completion zsh", "completion", "zsh", "--help")]
    [InlineData("run", "-d", "run", "--help")]
    [InlineData("run", "run", "-d", "-p", "80", "-h")]
    public void SubcommandHelp(string topic, params string[] args) =>
        Assert.Contains($"USAGE:\n  pen {topic} ", Render(args));

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("--help", "claude")]
    [InlineData("--docker", "--help")]
    [InlineData("--port", "0", "--help")]
    [InlineData("-d", "--help")]
    [InlineData("--help", "--version")]
    [InlineData("-h", "--version")]
    [InlineData("--version", "--help")]
    [InlineData("--version", "-h")]
    [InlineData("--help", "--", "-x")]
    public void HelpBeforeTheCommandIsPens_EvenWithABadValueOrVersion(params string[] args) =>
        Assert.Contains("USAGE:\n  pen [command] [options]", Render(args));

    [Theory]
    [InlineData("--dockr", "--dockr", "--help")]
    [InlineData("--dockr", "--dockr", "claude", "--help")]
    [InlineData("-x/pen", "-x/pen", "claude", "--help")]
    [InlineData("--dockr", "-d", "--dockr", "-h")]
    [InlineData("--dockr", "--dockr", "allow", "--help")]
    [InlineData("--dockr", "--dockr", "--version", "--help")]
    [InlineData("-", "-", "--help")]
    public void AnUnknownOptionBeforeTheCommandIsRefused_EvenWithHelp(string opt, params string[] args) =>
        Assert.Equal(($"unknown option \"{opt}\"", "Run 'pen --help' for usage."), Usage(args));

    [Fact]
    public void TheCommandToRunTakesUpToTheParsersMostArguments()
    {
        var most = Enumerable.Repeat("x", 100_000).ToArray();
        Assert.Equal(most, R(most).Command);
        Assert.Equal(most, R(["run", .. most]).Command);
        Assert.Equal(("too many arguments (at most 100,000)", "Run 'pen --help' for usage."),
            Usage([.. most, "x"]));
        Assert.Equal(("too many arguments (at most 100,000)", "Run 'pen run --help' for usage."),
            Usage(["run", .. most, "x"]));
        Assert.StartsWith("too many arguments", Refused(["-d", .. most, "x", "y"]).Message);
    }

    [Theory]
    [InlineData(null, 80)]
    [InlineData(0, 80)]
    [InlineData(1, 80)]
    [InlineData(5, 80)]
    [InlineData(39, 80)]
    [InlineData(40, 40)]
    [InlineData(120, 120)]
    public void HelpIsWrappedAtTheTerminalsWidth_UnlessItsNarrowerThanForty(int? terminal, int width) =>
        Assert.Equal(width, CommandTree.ChooseHelpWidth(terminal));

    [Fact]
    public void HelpAfterTheCommandBelongsToTheCommand()
    {
        Assert.Equal(["claude", "--help"], R("claude", "--help").Command);
        Assert.Equal(["claude", "--help"], R("run", "claude", "--help").Command);
        Assert.Equal(["--help"], R("run", "--", "--help").Command);
        Assert.IsType<RunInvocation>(P("run", "claude", "-h"));
        Assert.Equal(["claude", "-h"], R("-d", "claude", "-h").Command);
    }

    [Fact]
    public void OnlyDashHAndDashDashHelpAskForHelp()
    {
        foreach (var arg in new[] { "-?", "-H", "--Help", "-help" })
            Assert.StartsWith($"unknown option \"{arg}\"", Refused(arg).Message);
        Assert.Equal(["/?"], R("/?").Command);
        Assert.Equal(["/h"], R("/h").Command);
    }

    [Fact]
    public void HomeTakesExplain_OrResetWithOnePath()
    {
        Assert.Equal(new HomeInvocation(Explain: false), P("home"));
        Assert.Equal(new HomeInvocation(Explain: true), P("home", "--explain"));
        Assert.Equal(new HomeResetInvocation(".claude/settings.json"), P("home", "reset", ".claude/settings.json"));
        Assert.Equal(new HomeResetInvocation("skills/"), P("home", "reset", "skills/"));
        Assert.Equal(("missing the path", "Run 'pen home reset --help' for usage."), Usage("home", "reset"));
        Assert.StartsWith("unknown option \"-x\"", Refused("home", "reset", "-x").Message);
        Assert.StartsWith("unexpected argument \"b\"", Refused("home", "reset", "a", "b").Message);
        Assert.StartsWith("--explain doesn't go with reset", Refused("home", "--explain", "reset", "a").Message);
        Assert.StartsWith("unexpected argument \"--explain\"", Refused("home", "reset", "a", "--explain").Message);
        Assert.StartsWith("unexpected argument \"x\"", Refused("home", "--explain", "x").Message);
        Assert.Contains("Puts back one path Pen manages", Render("home", "reset", "--help"));
        Assert.Contains("--explain", Render("home", "--help"));
        Assert.Contains("pen home reset <path>", Render("home", "--help"));
    }

    [Fact]
    public void NoHeaderGoesWithPsAndWorktreeListOnly()
    {
        Assert.Equal(new PsInvocation(ShowHeader: true), P("ps"));
        Assert.Equal(new PsInvocation(ShowHeader: false), P("ps", "--no-header"));
        Assert.Equal(new PsInvocation(ShowHeader: false), P("ls", "--no-header"));
        Assert.Equal(new WorktreeListInvocation(ShowHeader: true), P("worktree", "list"));
        Assert.Equal(new WorktreeListInvocation(ShowHeader: false), P("worktree", "list", "--no-header"));
        Assert.Equal(new WorktreeListInvocation(ShowHeader: false), P("worktree", "ls", "--no-header"));
        Assert.StartsWith("unexpected argument \"--no-header\"", Refused("home", "--no-header").Message);
        Assert.Equal(["ps", "--no-header"], R("run", "ps", "--no-header").Command);
        Assert.Contains("--no-header", Render("ps", "--help"));
        Assert.Contains("--no-header", Render("worktree", "list", "--help"));
    }

    /// <summary>Renders System.CommandLine's help for <paramref name="args"/>, before Pen rewrites it.</summary>
    private static string RenderSystemHelp(params string[] args)
    {
        var c = Assert.IsType<BuiltinInvocation>(P(args));
        return Assert.IsType<CommandTree.DetailedHelpAction>(c.ParseResult.Action).RenderSystemHelp(c.ParseResult);
    }

    [Theory]
    [InlineData("Description: Usage: Options: Commands:", "--help")]
    [InlineData("Description: Usage: Arguments: Options:", "allow", "--help")]
    [InlineData("Description: Usage: Options:", "ps", "--help")]
    public void SystemCommandLineWritesTheSectionTitlesTheRewriteRelies_On(string titles, params string[] args)
    {
        var found = RenderSystemHelp(args).Split('\n').Where(line => line.Length > 0 && line[0] != ' ').ToList();
        Assert.Equal(titles.Split(' '), found);
        Assert.All(found, title => Assert.Contains(title, HelpText.SectionTitles));
        Assert.StartsWith("Description:\n", RenderSystemHelp(args), StringComparison.Ordinal);
    }

    [Fact]
    public void TheRootHelpAndSubcommandsKeepTheDescriptionHeading()
    {
        Assert.StartsWith("DESCRIPTION:\n  Runs coding agents in a sandbox", Render("--help"), StringComparison.Ordinal);
        Assert.StartsWith("DESCRIPTION:\n  list sessions, in every project", Render("ps", "--help"),
            StringComparison.Ordinal);
        // Apart from trailing spaces and capitalized section titles, System.CommandLine's text is kept as it is.
        var system = string.Join('\n', RenderSystemHelp("--help").Split('\n').Select(line => line.TrimEnd())
            .Select(line => HelpText.SectionTitles.Contains(line) ? line.ToUpperInvariant() : line));
        Assert.StartsWith(system, Render("--help"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("allow", "--help")]
    [InlineData("clean", "--help")]
    [InlineData("worktree", "add", "--help")]
    [InlineData("run", "--help")]
    public void NoHelpLineEndsInWhitespace(params string[] args)
    {
        Assert.Contains(" \n", RenderSystemHelp(args), StringComparison.Ordinal);
        Assert.DoesNotMatch("[ \t]\n", Render(args));
    }

    [Theory]
    [InlineData("allow", "allow domains in this project's sessions; with none, list blocked domains")]
    [InlineData("clean", "start this project's sandbox fresh; with --stale, clean up what's left behind")]
    public void TheAllowAndCleanDescriptionsFitOnTheirFirstLine(string name, string description)
    {
        Assert.StartsWith($"DESCRIPTION:\n  {description}\n\nUSAGE:", Render(name, "--help"), StringComparison.Ordinal);
        Assert.Matches($"\n  {name}( <[a-z]+>)? +{Regex.Escape(description[..20])}", Render("--help"));
    }

    [Fact]
    public void TheRewriteCapitalizesSectionTitles_AndColorsThemOnlyWhenColored()
    {
        const string help = "Description:\n  text  \n\nUsage:\n  pen x\nOptions:\n  -h  Usage:\n";
        Assert.Equal("DESCRIPTION:\n  text\n\nUSAGE:\n  pen x\nOPTIONS:\n  -h  Usage:\n", HelpText.Rewrite(help, color: false));
        Assert.Equal(
            "\u001b[36mDESCRIPTION:\u001b[0m\n  text\n\n\u001b[36mUSAGE:\u001b[0m\n  pen x\n" +
                "\u001b[36mOPTIONS:\u001b[0m\n  -h  Usage:\n",
            HelpText.Rewrite(help, color: true));
    }

    [Fact]
    public void TheHelpListsEverySubcommand_WithItsDescription_AndEachHasItsOwn()
    {
        var root = Render("--help");
        var subcommands = new Dictionary<string, string>
        {
            ["run"] = "Ctrl-C goes to the command",
            ["attach"] = "The session runs on until its agent and every",
            ["tools"] = "each with its default version",
            ["upgrade"] = "Logins and config are kept",
            ["allow"] = "(last 7 days) that still aren't allowed",
            ["deny"] = "Deny wins over every allow",
            ["init"] = "It never overwrites",
            ["trust"] = ".pen/ can be written by an agent",
            ["ps"] = "(pen exited, 1 attached)",
            ["home"] = "use pen run home",
            ["worktree"] = "use pen run worktree",
            ["sign"] = "Re-creates the commits in <base>..HEAD",
            ["clean"] = "projects still in use are listed and left alone",
            ["completion"] = "use pen run completion",
        };
        Assert.Contains("asks before removing any of it", Render("clean", "--help"));
        foreach (var (name, prose) in subcommands)
        {
            Assert.Matches($"\n  (list, ls, )?{name}( <[a-z]+>)? +[a-z]", root);
            var help = Render(name, "--help");
            Assert.Contains($"USAGE:\n  pen {name} ", help);
            Assert.Contains(prose, help);
        }
        Assert.Contains("\n  list, ls, ps ", root);
        Assert.Contains("pen <subcommand> --help", root);
        Assert.Contains("-d, --docker", root);
        Assert.Contains("-p, --port <n>", root);
        Assert.Contains("-t, --tool <spec>", root);
        Assert.Contains("pen claude --help is Claude's help", root);
        Assert.Contains("pen allow --defaults lists the domains", root);
        Assert.Contains("The options go before the command", Render("run", "--help"));
        Assert.Contains("the two don't go together", Render("trust", "--help"));
        Assert.DoesNotContain("<cmd>", root.Split("COMMANDS:")[0]);
        Assert.Contains("ports = [<n>, …]", Render("run", "--help"));
        Assert.Contains("-g, --global", Render("allow", "--help"));
        Assert.Contains("-g, --global", Render("deny", "--help"));
        Assert.Matches("\n  list, ls +list the main checkout and linked worktrees", Render("worktree", "--help"));
        Assert.Matches("\n  add <path> <commit-ish> +create a linked worktree", Render("worktree", "--help"));
        Assert.Contains("pen worktree add <path> [-b <branch> | --detach] [<commit-ish>]", Render("worktree", "--help"));
        Assert.Matches("\n  remove, rm <path> +remove a linked worktree", Render("worktree", "--help"));
        Assert.Contains("pen worktree remove <path> [--force]", Render("worktree", "--help"));
        Assert.Contains("The branch stays", Render("worktree", "remove", "--help"));
        Assert.Contains("Pen doesn't set up tracking", Render("worktree", "add", "--help"));
        Assert.Contains("never running Git, so it's safe while sessions run", Render("worktree", "list", "--help"));
    }

    [Fact]
    public void RenderedHelpFitsEightyColumns()
    {
        string[] names =
            ["run", "attach", "tools", "upgrade", "allow", "deny", "init", "trust", "ps", "home", "worktree", "sign",
                "clean", "completion"];
        foreach (var args in names.Select(name => new[] { name, "--help" }).Append(["--help"])
            .Append(["worktree", "list", "--help"]).Append(["completion", "query", "--help"])
            .Append(["home", "reset", "--help"]))
        {
            foreach (var line in Render(args).Split('\n'))
                Assert.True(line.TrimEnd().Length <= 80, line);
        }
    }

    [Fact]
    public void AllowDefaults()
    {
        Assert.IsType<ListDefaultDomainsInvocation>(P("allow", "--defaults"));
        Assert.IsType<ListBlockedInvocation>(P("allow"));
    }

    [Theory]
    [InlineData("allow", "--defaults", "a.io")]
    [InlineData("allow", "--defaults", "--global")]
    [InlineData("allow", "http://example.com")]
    [InlineData("allow", "1.2.3.4")]
    [InlineData("allow", "localhost")]
    [InlineData("allow", "--globl", "a.io")]
    [InlineData("allow", "--global")]
    [InlineData("sign", "--force")]
    [InlineData("sign", "a", "b")]
    public void BadAllowAndSignArgumentsAreUsageErrors(params string[] args)
    {
        var e = Assert.Throws<PenException>(() => P(args));
        Assert.Equal(2, e.ExitCode);
    }

    [Fact]
    public void Upgrade()
    {
        Assert.Equal(new UpgradeInvocation(NoCache: false), P("upgrade"));
        Assert.Equal(new UpgradeInvocation(NoCache: true), P("upgrade", "--no-cache"));
        Assert.Throws<PenException>(() => P("upgrade", "--clean"));
        Assert.Throws<PenException>(() => P("upgrade", "--cleen"));
    }

    [Fact]
    public void Clean()
    {
        Assert.IsType<CleanInvocation>(P("clean"));
        Assert.IsType<CleanStaleInvocation>(P("clean", "--stale"));
        Assert.Throws<PenException>(() => P("clean", "now"));
    }

    [Theory]
    [InlineData("ps", "-a")]
    [InlineData("ps", "all")]
    [InlineData("ls", "-a")]
    [InlineData("home", "x")]
    [InlineData("home", "--all")]
    [InlineData("worktree")]
    [InlineData("worktree", "x")]
    [InlineData("worktree", "list", "x")]
    [InlineData("worktree", "list", "--force")]
    [InlineData("init", "x")]
    [InlineData("tools", "x")]
    [InlineData("tools", "--all")]
    [InlineData("clean", "--yes")]
    [InlineData("clean", "--all")]
    [InlineData("clean", "--stale", "all")]
    public void PsAndCleanRejectOtherArguments(params string[] args)
    {
        var e = Assert.Throws<PenException>(() => P(args));
        Assert.Equal(2, e.ExitCode);
    }

    [Fact]
    public void DockerGoesWithACommandToRun()
    {
        Assert.False(R("claude").Docker);
        Assert.True(R("run", "--docker", "claude").Docker);
        Assert.Equal(["claude"], R("run", "--docker", "claude").Command);
        Assert.Equal(["claude", "--docker"], R("claude", "--docker").Command);
        Assert.True(R("-d", "claude").Docker);

        var shell = R("--docker");
        Assert.True(shell.Docker);
        Assert.Empty(shell.Command);

        var c = R("--docker", "codex", "exec", "hi");
        Assert.True(c.Docker);
        Assert.Equal(["codex", "exec", "hi"], c.Command);

        var r = R("--docker", "run", "allow");
        Assert.True(r.Docker);
        Assert.Equal(["allow"], r.Command);
        Assert.True(R("--docker", "--docker", "true").Docker);
        Assert.Equal(["ls"], R("--docker", "--", "ls").Command);
        Assert.Equal(["allow", "x.com"], R("-d", "--", "allow", "x.com").Command);
    }

    [Fact]
    public void PortIsRepeatable_InOrder_WithoutDuplicates()
    {
        Assert.Empty(R("claude").Ports);
        Assert.Empty(R("--docker", "claude").Ports);

        var c = R("--port", "3000", "--port=5173", "--port", "3000", "claude", "--port", "9");
        Assert.Equal([3000, 5173], c.Ports);
        Assert.Equal(["claude", "--port", "9"], c.Command); // after the command, it's the command's
        Assert.False(c.Docker);

        var shell = R("--port", "1");
        Assert.Empty(shell.Command);
        Assert.Equal([1], shell.Ports);

        var r = R("--port", "65535", "--docker", "--port", "8080", "run", "--", "ps");
        Assert.True(r.Docker);
        Assert.Equal([65535, 8080], r.Ports);
        Assert.Equal(["ps"], r.Command);
        Assert.Equal([80], R("--docker", "--port", "80", "--docker", "true").Ports);
        Assert.Equal([80], R("run", "--port", "80", "x").Ports);
        Assert.Equal([3000], R("-p", "3000", "claude").Ports);
        var next = R("-p", "80", "81", "claude"); // one value per --port
        Assert.Equal([80], next.Ports);
        Assert.Equal(["81", "claude"], next.Command);
    }

    [Fact]
    public void RunOptionsGoBeforeTheCommandAndAfterRun_AndMerge()
    {
        var c = R("-d", "run", "-p", "80", "claude");
        Assert.True(c.Docker);
        Assert.Equal([80], c.Ports);
        Assert.Equal(["claude"], c.Command);

        var merged = R("-p", "80", "-t", "pen-test", "run", "-p", "81", "-p", "80", "--tool=pen-test:1", "--docker", "x");
        Assert.Equal([80, 81], merged.Ports);
        Assert.Equal([new ToolSpec("pen-test", "1")], merged.Tools);
        Assert.True(merged.Docker);
        Assert.Equal(["x"], merged.Command);

        var dashed = R("run", "-d", "-p", "80", "-t", "pen-test", "--", "--docker");
        Assert.Equal(["--docker"], dashed.Command);
        Assert.True(dashed.Docker);
        Assert.Equal(["allow", "x.com"], R("run", "-d", "allow", "x.com").Command);
        Assert.StartsWith("--tool: pen-test:1 and pen-test:2 can't be used together",
            Refused("-t", "pen-test", "run", "-t", "pen-test:2", "claude").Message);
        Assert.Equal(("--port: \"0\" isn't a port number (1 to 65535)", "Run 'pen run --help' for usage."),
            Usage("run", "-p", "0", "claude"));
    }

    [Theory]
    [InlineData("--port", "80")]
    [InlineData("--port=80")]
    [InlineData("--port:80")]
    [InlineData("-p", "80")]
    [InlineData("-p=80")]
    [InlineData("-p:80")]
    [InlineData("--tool", "pen-test")]
    [InlineData("--tool=pen-test")]
    [InlineData("--tool:pen-test")]
    [InlineData("-t", "pen-test")]
    [InlineData("-t=pen-test")]
    [InlineData("-t:pen-test")]
    [InlineData("--docker")]
    [InlineData("-d")]
    public void EveryFormOfARunOptionLeavesTheCommandsArgumentsAlone(params string[] option)
    {
        string[] command = ["claude", "--help", "-p", "1", "--tool=x", "-d", "--", "-h", "--version"];
        string[][] lines = [[.. option, .. command], ["run", .. option, .. command], [.. option, "run", .. command]];
        foreach (var args in lines)
        {
            var c = R(args);
            Assert.Equal(command, c.Command);
            Assert.True(c.Docker || c.Ports.SequenceEqual([80]) || c.Tools.SequenceEqual([new ToolSpec("pen-test", "1")]));
        }
    }

    [Theory]
    [InlineData("--port")]
    [InlineData("--port=")]
    [InlineData("--port", "0")]
    [InlineData("--port", "65536")]
    [InlineData("--port", "-1")]
    [InlineData("--port", "+80")]
    [InlineData("--port", " 80")]
    [InlineData("--port", "80x")]
    [InlineData("--port", "0x50")]
    [InlineData("--port", "99999999999")]
    [InlineData("--port", "claude")]
    [InlineData("--port=8o", "ls")]
    [InlineData("--docker", "--port", "ls")]
    [InlineData("--port", "--", "claude")]
    [InlineData("--port", "--help")]
    [InlineData("-p", "0", "claude")]
    [InlineData("-p", "0", "run", "claude")]
    [InlineData("-p", "0", "allow", "x.com")]
    [InlineData("--port", "0", "allow", "x.com")]
    [InlineData("--port", "x", "tools")]
    [InlineData("-p", "80", "-p")]
    [InlineData("-p", "80", "-p", "--", "x")]
    [InlineData("run", "-p")]
    [InlineData("run", "-p", "x", "claude")]
    public void BadPortsAreUsageErrors(params string[] args)
    {
        var e = Assert.Throws<PenException>(() => P(args));
        Assert.Equal(2, e.ExitCode);
        Assert.StartsWith("--port: ", e.Message);
    }

    [Fact]
    public void AMissingValueIsSaidSo()
    {
        Assert.Equal("--port: missing the port number", Refused("--port").Message);
        Assert.Equal("--port: missing the port number", Refused("-p", "80", "-p", "--", "x").Message);
        Assert.Equal("--tool: missing the tool (name or name:version)", Refused("--tool=").Message);
        Assert.Equal("--port: missing the port number", Refused("--port=", "80", "claude").Message);
        Assert.Equal("--port: missing the port number", Refused("-p:", "80", "claude").Message);
        Assert.Equal("--tool: missing the tool (name or name:version)",
            Refused("--tool=", "pen-test", "claude").Message);
        Assert.Equal(("--tool: missing the tool (name or name:version)", "Run 'pen run --help' for usage."),
            Usage("run", "-t=", "pen-test", "claude"));
        Assert.Equal("--tool: missing the tool (name or name:version)", Refused("run", "-t").Message);
    }

    [Theory]
    [InlineData("upgrade")]
    [InlineData("allow")]
    [InlineData("deny")]
    [InlineData("sign")]
    [InlineData("clean")]
    [InlineData("clean", "--stale")]
    [InlineData("ps")]
    [InlineData("init")]
    [InlineData("tools")]
    [InlineData("ls")]
    [InlineData("home")]
    [InlineData("trust", "--yes")]
    public void PortWithAnythingButRunningIsAnError(params string[] what)
    {
        Assert.Equal(($"--port goes only with a command to run, not pen {what[0]}", "Run 'pen --help' for usage."),
            Usage(["--port", "3000", .. what]));
        Assert.StartsWith("--docker goes only", Refused(["--docker", "--port", "3000", .. what]).Message);
        Assert.StartsWith("--tool goes only", Refused(["-t", "pen-test", "-d", .. what]).Message);
    }

    [Fact]
    public void ASubcommandsOwnErrorComesBeforeTheRunOptionsPlace() =>
        Assert.StartsWith("\"bad\" isn't a domain", Refused("--port", "3000", "allow", "bad").Message);

    [Fact]
    public void ARunOptionWithHelpIsHelp_AndWithVersionAnError()
    {
        Assert.Contains("USAGE:", Render("--port", "3000", "--help"));
        Assert.Equal(("--version option cannot be combined with other arguments.", "Run 'pen --help' for usage."),
            Usage("--port", "3000", "--version"));
    }

    [Fact]
    public void FlagPortsAppendToConfigPorts_WithoutDuplicates_FlagWinning()
    {
        Assert.Empty(Port.Merge([], []));
        Assert.Equal([new(3000, false), new(5173, false)], Port.Merge([3000, 5173], []));
        Assert.Equal([new(3000, false), new(5173, true), new(8080, true)], Port.Merge([3000, 5173], [8080, 5173]));
        Assert.Equal([new(9, true)], Port.Merge([], [9]));
    }

    [Theory]
    [InlineData("-v")]
    [InlineData("--dockr")]
    [InlineData("--DOCKER")]
    [InlineData("-?")]
    [InlineData("-dp")]
    [InlineData("-p80")]
    [InlineData("-tgo")]
    [InlineData("-")]
    public void UnknownOptionsAreErrors(string opt) =>
        Assert.Equal(($"unknown option \"{opt}\"", "Run 'pen --help' for usage."), Usage(opt, "claude"));

    [Theory]
    [InlineData("-dp", "-dp", "3000")]
    [InlineData("-dp", "-dp", "3000", "claude")]
    [InlineData("--dockr", "--dockr", "allow", "x.com")]
    [InlineData("--dockr", "-d", "--dockr", "run", "claude")]
    [InlineData("-x", "-d", "-x", "claude")]
    [InlineData("--dockr", "--dockr", "--", "claude")]
    [InlineData("-x/pen", "-x/pen", "claude")]
    public void AnUnknownOptionIsRefused_WhereverItIsBeforeTheCommand(string opt, params string[] args) =>
        Assert.Equal($"unknown option \"{opt}\"", Refused(args).Message);

    [Fact]
    public void HelpAndVersion()
    {
        Assert.IsType<BuiltinInvocation>(P("--help"));
        Assert.IsType<BuiltinInvocation>(P("-h"));
        Assert.Matches("^pen [0-9]+\\.[0-9]+\\.[0-9]+.*\n$", Render("--version"));
        Assert.StartsWith("--version option cannot be combined with other arguments.", Refused("--version", "x").Message);
        Assert.StartsWith("--version option cannot be combined", Refused("--version", "--docker").Message);
    }

    [Fact]
    public void ResponseFilesAndDirectivesArePassedLiterally()
    {
        using var t = new TempDir();
        var file = Path.Combine(t.Sub("cwd"), "args");
        File.WriteAllText(file, "--docker\nallow\n");
        var at = "@" + file;
        string[][] lines = [[at], ["claude", at], ["run", at], ["--", at], ["-d", at], ["[diagram]"],
            ["[diagram]", "claude"], ["claude", "[diagram]"], ["[suggest]"], ["-d", "[diagram]", "x"],
            ["run", "[diagram]"], ["[x]", "--help"], ["run", "-d", "[diagram]"]];
        foreach (var args in lines)
        {
            var c = R(args);
            Assert.Equal(args.SkipWhile(a => a is "run" or "--" or "-d"), c.Command);
        }
        Assert.StartsWith($"\"{at}\" isn't a domain", Refused("allow", at).Message);
    }

    [Fact]
    public void AFirstArgumentNamedLikePenIsntDropped()
    {
        var name = System.CommandLine.RootCommand.ExecutableName;
        Assert.Equal(["pen", "x"], R("pen", "x").Command);
        Assert.Equal(["pen", "pen", "x"], R("pen", "pen", "x").Command);
        Assert.Equal([name, "x"], R(name, "x").Command);
        Assert.Equal([name, name], R("-d", name, name).Command);
        Assert.Equal(["./" + name, "--help"], R("./" + name, "--help").Command);
        Assert.StartsWith($"unknown option \"-x/{name}\"", Refused("-x/" + name, "claude").Message);
    }

    [Fact]
    public void AnUnknownOptionAfterARunOptionIsAUsageError() =>
        Assert.Equal(2, Assert.Throws<PenException>(() => CommandParser.Parse(["--tool", "pen-test", "--nope"], () => null, RecipeCatalog.Embedded)).ExitCode);
}
