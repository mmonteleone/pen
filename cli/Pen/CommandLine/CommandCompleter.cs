using System.CommandLine;
using Pen.Tools;
using SclCommand = System.CommandLine.Command;

namespace Pen.CommandLine;

/// <summary>Finds what the last word of an unfinished command line could be, for the shells' Tab.</summary>
/// <param name="tree">Pen's command line, which names, aliases, arity and descriptions come from.</param>
/// <param name="findSessions">Finds the sessions pen attach could attach to, by ID.</param>
/// <param name="findWorktrees">Finds the repo's linked worktrees, as paths in the form the given word has.</param>
/// <remarks>
/// <para>
/// <see cref="CommandBoundary.Scan"/> says where the name of the command to run is, as for the parser, and everything
/// after it is that command's: only file names are offered there. No program's own completion is ever asked for, since
/// many run the program, which would be on the host, outside the sandbox.
/// </para>
/// <para>
/// System.CommandLine's own completions don't fit: they know nothing of that boundary, offer --help in place of a
/// value, and match anywhere in a name. Everything here is an ordinal prefix match. The sources are called only where
/// their values go.
/// </para>
/// </remarks>
internal sealed class CommandCompleter(
    CommandTree tree,
    Func<IEnumerable<CompletionCandidate>> findSessions,
    Func<string, IEnumerable<CompletionCandidate>> findWorktrees)
{
    /// <summary>Completes the last of <paramref name="words"/>.</summary>
    /// <param name="words">
    /// Every word after pen up to the cursor, the last possibly empty; none is the same as an empty one.
    /// </param>
    public Completion Complete(IReadOnlyList<string> words)
    {
        var word = words.Count > 0 ? words[^1] : "";
        var before = words.Take(words.Count - 1).ToList();
        var scan = CommandBoundary.Scan(before, tree);
        return scan.End switch
        {
            BoundaryEnd.Arguments => CompleteAtOptions(
                scan.Command, scan.Options, word, () => FindCommands(scan.Command)),
            // The word right after the -- is the command's name, and may not be an option.
            BoundaryEnd.DoubleDash when scan.Index == before.Count - 1 => Match(word, FindAgents()),
            BoundaryEnd.DoubleDash or BoundaryEnd.Program => Completion.Files,
            BoundaryEnd.Subcommand => CompleteSubcommand(scan.Command, before, scan.Index + 1, word),
            _ => Completion.Nothing,
        };
    }

    /// <summary>Completes a word after a subcommand that runs no command.</summary>
    /// <param name="command">The subcommand.</param>
    /// <param name="before">The words before <paramref name="word"/>.</param>
    /// <param name="start">Where the words after the subcommand's name start.</param>
    /// <param name="word">The word to complete.</param>
    private Completion CompleteSubcommand(SclCommand command, List<string> before, int start, string word)
    {
        var arguments = 0;
        var skipped = CommandBoundary.SkipOptions(before, start, FindOptions(command));
        var given = skipped.Given.ToList();
        while (skipped.Index < before.Count)
        {
            var next = skipped.Index + 1;
            if (before[skipped.Index] == CommandBoundary.EndOfOptions)
                return Match(word, FindArgument(command, arguments + before.Count - next, word));
            // A command's own subcommands come before any argument.
            var subcommand = arguments > 0
                ? null
                : command.Subcommands.FirstOrDefault(c => CommandBoundary.IsNamed(c, before[skipped.Index]));
            if (subcommand is null)
                arguments++;
            else
                command = subcommand;
            skipped = CommandBoundary.SkipOptions(before, next, FindOptions(command));
            given.AddRange(skipped.Given);
        }
        return CompleteAtOptions(command, skipped with { Given = given }, word, () => arguments == 0
            && command.Subcommands.Count > 0
                ? new(DescribeSubcommands(command), OffersFiles: false)
                : FindArgument(command, arguments, word));
    }

    /// <summary>
    /// Completes a word where <paramref name="command"/>'s options can go: an option's value, an option, or else what
    /// <paramref name="findOthers"/> finds.
    /// </summary>
    private Completion CompleteAtOptions(
        SclCommand command,
        SkippedOptions skipped,
        string word,
        Func<Completion> findOthers)
    {
        if (skipped.AwaitsValue is { } awaiting)
            return Match(word, FindValues(awaiting));
        var options = FindOptions(command);
        if (CommandBoundary.FindOption(word, options) is { Attached: { } value } attached)
        {
            var option = word[..^value.Length];
            return Match(word, FindValues(attached.Option).Select(c => c with { Option = option }));
        }
        return word.StartsWith('-')
            ? Match(word, DescribeOptions(options, skipped.Given, withShort: word == "-"))
            : Match(word, findOthers());
    }

    /// <summary>Keeps the candidates that start with <paramref name="word"/>.</summary>
    private static Completion Match(string word, Completion completion) => completion with
    {
        Candidates = [.. completion.Candidates.Where(c => c.Word.StartsWith(word, StringComparison.Ordinal))],
    };

    private static Completion Match(string word, IEnumerable<CompletionCandidate> candidates) =>
        Match(word, new Completion([.. candidates], OffersFiles: false));

    /// <summary>Finds the values of <paramref name="option"/>: an offered tool, a session's ID or nothing.</summary>
    private IEnumerable<CompletionCandidate> FindValues(Option option)
    {
        if (option == tree.RootOptions.Tool || option == tree.RunOptions.Tool)
            return tree.Catalog.Offered.Select(Describe);
        return option == tree.AttachSession ? findSessions() : [];
    }

    /// <summary>Finds the values of <paramref name="command"/>'s argument at <paramref name="index"/>.</summary>
    /// <returns>The values, for the word being completed, and whether file names go there too.</returns>
    private Completion FindArgument(SclCommand command, int index, string word)
    {
        var argument = command.Arguments.ElementAtOrDefault(index);
        if (argument == tree.WorktreeRemovePath)
            return new([.. findWorktrees(word)], OffersFiles: true);
        return argument == tree.WorktreeAddPath ? Completion.Files : Completion.Nothing;
    }

    /// <summary>
    /// Finds what can be named where the command to run is: the agents, and Pen's subcommands at the root.
    /// </summary>
    private Completion FindCommands(SclCommand command) =>
        new([.. command == tree.Root ? DescribeSubcommands(command) : [], .. FindAgents()], OffersFiles: false);

    private IEnumerable<CompletionCandidate> FindAgents() =>
        tree.Catalog.Offered.Where(recipe => recipe.IsAgent).Select(Describe);

    private static CompletionCandidate Describe(Recipe recipe) =>
        new(recipe.Name, $"{(recipe.IsAgent ? "agent" : "tool")}, default {recipe.Default}");

    /// <summary>Lists a command's visible subcommands by their names, not their aliases.</summary>
    private static List<CompletionCandidate> DescribeSubcommands(SclCommand command) =>
    [
        .. command.Subcommands.Where(c => !c.Hidden)
            .Select(c => new CompletionCandidate(c.Name, c.Description ?? "")),
    ];

    /// <summary>Finds a command's options, help among them.</summary>
    private List<Option> FindOptions(SclCommand command) =>
        command == tree.Root ? [.. command.Options] : [.. command.Options, tree.Help];

    /// <summary>
    /// Lists the visible options not <paramref name="given"/> yet, those that can be repeated always, in their long
    /// forms and, when <paramref name="withShort"/> is on, their short ones too.
    /// </summary>
    private static IEnumerable<CompletionCandidate> DescribeOptions(
        IReadOnlyList<Option> options,
        IReadOnlyList<Option> given,
        bool withShort)
    {
        foreach (var option in options.Where(option => !option.Hidden))
        {
            // By name: --docker before run and after it are two options with one meaning.
            if (option.Arity.MaximumNumberOfValues <= 1 && given.Any(g => g.Name == option.Name))
                continue;
            foreach (var name in option.Aliases.Prepend(option.Name))
            {
                if (withShort || name.StartsWith("--", StringComparison.Ordinal))
                    yield return new("", option.Description ?? "") { Option = name };
            }
        }
    }
}
