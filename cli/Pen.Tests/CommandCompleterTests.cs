using System.CommandLine;
using SclCommand = System.CommandLine.Command;

namespace Pen.Tests;

/// <summary>What Tab offers at each place of the command line, by the embedded recipes and fixed sources.</summary>
public class CommandCompleterTests
{
    private static readonly CommandTree Tree = new(() => null, RecipeCatalog.Embedded);

    private static readonly string[] Agents =
        [.. RecipeCatalog.Embedded.Offered.Where(r => r.IsAgent).Select(r => r.Name)];

    private static readonly string[] Recipes = [.. RecipeCatalog.Embedded.Offered.Select(r => r.Name)];

    private static readonly string[] Subcommands =
        [.. Tree.Root.Subcommands.Where(c => !c.Hidden).Select(c => c.Name)];

    private static Completion Complete(params string[] words) => new CommandCompleter(
        Tree,
        () => [new("12ab34cd", "~/p: claude"), new("12ffffff", "~/q: codex"), new("99999999", "~/r: make")],
        word => [new(word.StartsWith('/') ? "/src/pen-x" : "../pen-x", "x"), new("../other", "y")]).Complete(words);

    private static string[] Words(Completion completion) => [.. completion.Candidates.Select(c => c.Word)];

    private static void AssertOffers(string[] expected, bool files, params string[] words)
    {
        var completion = Complete(words);
        Assert.Equal(expected, Words(completion));
        Assert.Equal(files, completion.OffersFiles);
    }

    [Theory]
    [InlineData("")]
    [InlineData("--docker", "")]
    [InlineData("--tool", "go", "-p", "80", "")]
    [InlineData("--tool=go", "")]
    public void AtTheFirstWord_SubcommandsAndAgents(params string[] words) =>
        AssertOffers([.. Subcommands, .. Agents], false, words);

    [Fact]
    public void WithNoWords_ItsTheFirstWord() => AssertOffers([.. Subcommands, .. Agents], false);

    [Fact]
    public void MatchingIsByPrefix_Ordinal()
    {
        AssertOffers(["watch", "worktree"], false, "w");
        AssertOffers(["claude"], false, "clau");
        AssertOffers([], false, "W");
        AssertOffers([], false, "llow");
        AssertOffers([], false, "no-such-thing");
    }

    [Fact]
    public void AliasesArentOffered_ButTheWordsAfterThemAre()
    {
        Assert.DoesNotContain("ls", Words(Complete("l")));
        Assert.DoesNotContain("list", Words(Complete("l")));
        AssertOffers(["remove"], false, "worktree", "r");
        AssertOffers(["--no-header"], false, "ls", "--n");
        AssertOffers(["--no-header"], false, "worktree", "ls", "--n");
        AssertOffers(["../pen-x"], true, "worktree", "rm", "../p");
    }

    [Fact]
    public void OptionsAppearOnceTheWordStartsWithADash_ShortOnesForALoneDash()
    {
        AssertOffers(["--docker", "--port", "--tool", "--help", "--version"], false, "--");
        AssertOffers(["--docker", "-d", "--port", "-p", "--tool", "-t", "--help", "-h", "--version"], false, "-");
        AssertOffers([], false, "-d");
        AssertOffers(["--docker", "--port", "--tool", "--help"], false, "run", "--");
        AssertOffers(["--session", "--help"], false, "attach", "--");
        AssertOffers(["--global", "--defaults", "--help"], false, "allow", "--");
        AssertOffers(["--global", "-g", "--help", "-h"], false, "deny", "x.com", "-");
        AssertOffers(["-b", "--detach", "--help", "-h"], false, "worktree", "add", "-");
        AssertOffers(["--force", "--help"], false, "worktree", "remove", "../x", "--");
        AssertOffers([], false, "allow", "--x");
        Assert.DoesNotContain(Words(Complete("worktree", "remove", "")), word => word.StartsWith('-'));
    }

    [Fact]
    public void AnOptionGivenIsntOfferedAgain_ButPortAndToolAre()
    {
        AssertOffers(["--port", "--tool", "--help", "--version"], false, "-d", "-p", "80", "--tool=go", "--");
        AssertOffers(["--port", "--tool", "--help"], false, "--docker", "run", "--port", "1", "--");
        AssertOffers(["--help"], false, "attach", "--session", "x", "--");
        AssertOffers(["--help"], false, "attach", "--session=x", "--");
        AssertOffers(["--list", "--help"], false, "trust", "-y", "--");
        AssertOffers(["--help"], false, "worktree", "remove", "--force", "../x", "--");
        AssertOffers(["--detach", "--help"], false, "worktree", "add", "-b", "x", "--");
    }

    [Theory]
    [InlineData("--tool", "")]
    [InlineData("-t", "")]
    [InlineData("run", "--tool", "")]
    [InlineData("--tool", "go", "run", "-t", "")]
    public void AToolsValueIsAnOfferedRecipe_WithoutAVersion(params string[] words)
    {
        AssertOffers(Recipes, false, words);
        Assert.DoesNotContain("pen-test", Recipes); // a hidden recipe
        AssertOffers([], false, [.. words[..^1], "go:"]);
        AssertOffers([], false, [.. words[..^1], "-"]);
    }

    [Fact]
    public void AValueAfterAnEqualsSignOrColonCompletesTheWholeWord()
    {
        AssertOffers(["--tool=go"], false, "--tool=g");
        AssertOffers(["-t=go"], false, "-t=g");
        AssertOffers(["--tool:go"], false, "run", "--tool:g");
        AssertOffers([.. Recipes.Select(name => "--tool=" + name)], false, "--tool=");
        AssertOffers(["--session=12ab34cd", "--session=12ffffff"], false, "attach", "--session=12");
        AssertOffers([], false, "--port=");
        AssertOffers([], false, "--docker=");
        AssertOffers([], false, "--help=");
        AssertOffers([], false, "worktree", "add", "-b=");
    }

    [Theory]
    [InlineData("--port", "")]
    [InlineData("-p", "8")]
    [InlineData("run", "--port", "")]
    [InlineData("worktree", "add", "-b", "")]
    [InlineData("worktree", "add", "-b", "--")]
    [InlineData("worktree", "add", "../x", "")]
    [InlineData("worktree", "remove", "../x", "")]
    [InlineData("worktree", "list", "")]
    [InlineData("worktree", "nope", "")]
    [InlineData("worktree", "--", "")]
    [InlineData("sign", "")]
    [InlineData("home", "reset", "")]
    [InlineData("home", "reset", ".cl")]
    [InlineData("home", "reset", "x", "")]
    [InlineData("allow", "")]
    [InlineData("allow", "x.com", "")]
    [InlineData("deny", "")]
    [InlineData("tools", "")]
    [InlineData("--nope", "")]
    [InlineData("--help", "")]
    [InlineData("--version", "")]
    [InlineData("run", "--help", "")]
    [InlineData("completion", "query", "")]
    [InlineData("completion", "query", "--", "")]
    public void WherePenHasNoValuesItOffersNothing_NotEvenFiles(params string[] words) =>
        AssertOffers([], false, words);

    [Fact]
    public void AttachSessionOffersTheSessions()
    {
        AssertOffers(["12ab34cd", "12ffffff", "99999999"], false, "attach", "--session", "");
        AssertOffers(["12ffffff"], false, "attach", "--session", "12f");
        AssertOffers([], false, "attach", "--session", "x");
        AssertOffers(Agents, false, "attach", "--session", "12ab34cd", "");
    }

    [Theory]
    [InlineData("run", "")]
    [InlineData("attach", "")]
    [InlineData("--docker", "run", "--tool", "go", "")]
    [InlineData("run", "--", "")]
    [InlineData("attach", "--", "")]
    [InlineData("--", "")]
    public void AtTheProgramsName_Agents(params string[] words)
    {
        AssertOffers(Agents, false, words);
        AssertOffers([], false, [.. words[..^1], "ma"]);
    }

    [Theory]
    [InlineData("claude", "")]
    [InlineData("claude", "--")]
    [InlineData("claude", "--tool", "")]
    [InlineData("claude", "--", "")]
    [InlineData("--docker", "make", "")]
    [InlineData("run", "make", "")]
    [InlineData("run", "--", "make", "")]
    [InlineData("run", "--", "--tool", "")]
    [InlineData("run", "--nope", "")]
    [InlineData("attach", "make", "-")]
    [InlineData("attach", "--session", "x", "make", "")]
    [InlineData("--", "run", "")]
    [InlineData("run", "worktree", "")]
    public void AfterTheProgramsName_FileNamesOnly(params string[] words) => AssertOffers([], true, words);

    [Fact]
    public void AGroupOffersItsVisibleSubcommands()
    {
        AssertOffers(["list", "add", "remove"], false, "worktree", "");
        AssertOffers(["bash", "zsh", "fish"], false, "completion", "");
        AssertOffers(["reset"], false, "home", "");
        AssertOffers(["reset"], false, "home", "--explain", "");
        AssertOffers([], false, "completion", "q");
    }

    [Fact]
    public void HomeOffersExplain_AndResetItsHelp()
    {
        AssertOffers(["--explain", "--help"], false, "home", "--");
        AssertOffers(["--help"], false, "home", "reset", "--");
    }

    [Fact]
    public void WorktreeRemoveOffersTheWorktrees_ThenFiles()
    {
        AssertOffers(["../pen-x", "../other"], true, "worktree", "remove", "");
        AssertOffers(["/src/pen-x"], true, "worktree", "remove", "--force", "/");
        AssertOffers(["../pen-x"], true, "worktree", "remove", "--", "../p");
        AssertOffers([], true, "worktree", "remove", "~/");
        AssertOffers([], true, "worktree", "remove", "src/");
    }

    [Fact]
    public void WorktreeAddsPathIsAFileName()
    {
        AssertOffers([], true, "worktree", "add", "");
        AssertOffers([], true, "worktree", "add", "-b", "x", "../");
        AssertOffers([], true, "worktree", "add", "--detach", "");
    }

    [Fact]
    public void SourcesAreReadOnlyWhereTheirValuesGo()
    {
        var calls = new List<string>();
        var completer = new CommandCompleter(
            Tree,
            () =>
            {
                calls.Add("sessions");
                return [];
            },
            word =>
            {
                calls.Add("worktrees " + word);
                return [];
            });

        foreach (var words in (string[][])[[""], ["-"], ["attach", ""], ["attach", "--"], ["run", "x", ""],
            ["worktree", ""], ["worktree", "remove", "-"], ["worktree", "add", ""], ["--tool", ""]])
        {
            completer.Complete(words);
        }
        Assert.Empty(calls);

        completer.Complete(["attach", "--session", "a"]);
        completer.Complete(["worktree", "remove", "../b"]);
        Assert.Equal(["sessions", "worktrees ../b"], calls);
    }

    public static TheoryData<string[]> CommandLines => new(
        ["claude"], ["claude", "--help"], ["--docker", "claude", "x"], ["-d", "-p", "80", "--tool=go", "make", "-k"],
        ["--tool", "run", "run", "x"], ["--tool=", "go", "make"], ["--port", "--docker", "make"],
        ["run", "clean", "y"], ["run", "-d", "clean"], ["run", "--nope", "x"], ["run", "--version"],
        ["run", "--tool", "go", "--port=1", "ls", "-la"], ["attach", "make", "x"],
        ["attach", "--session", "id", "make", "-k"], ["attach", "--session=id", "--docker"], ["LS", "x"], ["", "x"],
        ["--", "run", "x"], ["run", "--", "--help"], ["--help", "claude"], ["--nope", "claude"], ["run", "-h", "x"],
        ["allow", "x.com"], ["worktree", "remove", "x"], ["completion", "bash"], ["--docker"], ["--tool"], []);

    /// <summary>
    /// The completer takes the word after the one the parser runs as that program's, and that word itself as a name.
    /// </summary>
    [Theory]
    [MemberData(nameof(CommandLines))]
    public void TheCompleterAgreesWithTheBoundaryOnWhereTheProgramsNameIs(string[] args)
    {
        var bounded = CommandBoundary.Insert(args, Tree);
        var dash = bounded.Count > args.Length
            ? bounded.Index().First(entry => args.ElementAtOrDefault(entry.Index) != entry.Item).Index
            : (int?)null;
        // A -- that was there already is followed by the name, except among a subcommand's arguments.
        var name = dash ?? (Array.IndexOf(args, "--") is >= 0 and var given ? given + 1 : int.MaxValue);

        for (var count = 0; count <= args.Length; count++)
        {
            if (Complete([.. args[..count], ""]).OffersFiles != count > name
                && !args[..count].SequenceEqual(["worktree", "remove"]))
            {
                Assert.Fail($"pen {string.Join(' ', args[..count])} <Tab>: the program's name is at {name}");
            }
        }
    }

    /// <summary>Every visible subcommand and option is offered at its place, with its description.</summary>
    [Fact]
    public void TheWholeTreeIsOffered_ButNothingHidden()
    {
        var seen = new List<string>();
        Walk(Tree.Root, []);
        Assert.Contains("completion", seen);
        Assert.Contains("worktree add --detach", seen);
        Assert.DoesNotContain(seen, path => path.Contains("query"));

        void Walk(SclCommand command, string[] path)
        {
            var offered = Complete([.. path, ""]).Candidates;
            foreach (var subcommand in command.Subcommands)
            {
                var candidate = offered.SingleOrDefault(c => c.Word == subcommand.Name);
                Assert.Equal(subcommand.Hidden, candidate is null);
                if (candidate is null)
                    continue;
                Assert.Equal(subcommand.Description, candidate.Description);
                seen.Add(string.Join(' ', [.. path, subcommand.Name]));
                Walk(subcommand, [.. path, subcommand.Name]);
            }
            var options = Complete([.. path, "-"]).Candidates;
            foreach (var option in command.Options.Where(o => !o.Hidden).Append(Tree.Help))
            {
                foreach (var name in option.Aliases.Prepend(option.Name))
                    Assert.Equal(option.Description, options.Single(c => c.Word == name).Description);
                seen.Add(string.Join(' ', [.. path, option.Name]));
            }
            Assert.All(options.Concat(offered), c => Assert.NotEqual("", c.Description));
            // All of them are written: none fails the check of what a shell takes as a plain word.
            Assert.All(options.Concat(offered), c => Assert.True(Completion.IsSafe(c), c.Word));
        }
    }

    [Theory]
    [InlineData("$(touch PWNED)")]
    [InlineData("../$(touch${IFS}PWNED)")]
    [InlineData("a`id`")]
    [InlineData("a;id")]
    [InlineData("a b")]
    [InlineData("a'b")]
    [InlineData("a\"b")]
    [InlineData("a\nb")]
    [InlineData("a\tb")]
    [InlineData("a\x1b[2Jb")]
    [InlineData("a\\b")]
    [InlineData("a|b")]
    [InlineData("a&b")]
    [InlineData("a>b")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a[b]")]
    [InlineData("{a,b}")]
    [InlineData("a#b")]
    [InlineData("a!b")]
    [InlineData("~a")]
    [InlineData("a^b")]
    [InlineData("a\0b")]
    [InlineData("a\u00a0b")]
    [InlineData("a\u202eb")]
    [InlineData("a\ufffdb")]
    [InlineData("-rf")]
    [InlineData("--force")]
    [InlineData("")]
    public void AValueAShellWouldntTakeAsAPlainWordIsDropped(string value)
    {
        Assert.Equal("files\nsafe\n",
            new Completion([new(value, "x"), new("safe", "")], OffersFiles: true).Format());
        if (value.Length > 0) // none is the option alone
        {
            Assert.Equal("none\n",
                new Completion([new(value, "x") { Option = "--session=" }], OffersFiles: false).Format());
        }
    }

    [Theory]
    [InlineData("../pen-x_1.2/@a%b+c,d:e=f")]
    [InlineData("/src/größe/名前١")]
    [InlineData("/src/\U00020000")]
    public void LettersDigitsAndPlainPunctuationAreKept(string value) =>
        Assert.Equal($"none\n{value}\n", new Completion([new(value, "")], OffersFiles: false).Format());

    [Fact]
    public void ADescriptionCantAddALineOrATab_OrReachTheTerminal() =>
        Assert.Equal("none\nx\ta\\nb\\tc\\x1b[2J\\u202ed\n--docker\td\n",
            new Completion(
                [new("x", "a\nb\tc\x1b[2J\u202ed"), new("", "d") { Option = "--docker" }],
                OffersFiles: false).Format());
}
