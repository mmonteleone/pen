using System.CommandLine;
using SclCommand = System.CommandLine.Command;

namespace Pen.CommandLine;

/// <summary>Marks where the command to run starts, so that everything from its name on is passed to it.</summary>
/// <remarks>
/// Pen's options end at the command's name (pen claude --help is Claude's help), which System.CommandLine
/// can't express, so a -- goes in before the name and the parser takes everything after it as the command.
/// Scanning from the start, the options for running are skipped with their values; the first other argument
/// decides. One starting with - (--, help, version or an unknown option) is left to the parser, as is a
/// subcommand's name, except run's and attach's: after run and its options for running, or attach and its
/// --session, help and -- are left to the parser and anything else is the command. Any other argument is the
/// command. Option and subcommand names come from <see cref="CommandTree"/>, and values are found as the parser
/// finds them: attached after the first : or = of a known option, otherwise the next argument, whatever it starts
/// with, unless it's --.
/// </remarks>
internal static class CommandBoundary
{
    /// <summary>The argument that ends the options.</summary>
    public const string EndOfOptions = "--";

    /// <summary>Inserts -- before the command to run in <paramref name="args"/>, if there's one to mark.</summary>
    /// <returns>The arguments to parse.</returns>
    public static IReadOnlyList<string> Insert(IReadOnlyList<string> args, CommandTree tree)
    {
        var result = args.ToList();
        var scan = Scan(args, tree);
        if (scan.End == BoundaryEnd.Program)
            result.Insert(scan.Index, EndOfOptions);
        return result;
    }

    /// <summary>
    /// Finds where the options for running end in <paramref name="args"/>, and what's there: the one place that
    /// decides where the name of the command to run is, for <see cref="Insert"/> and <see cref="CommandCompleter"/>.
    /// </summary>
    public static BoundaryScan Scan(IReadOnlyList<string> args, CommandTree tree)
    {
        var options = SkipOptions(args, 0, tree.RootOptions.All);
        if (options.Index == args.Count)
            return new(BoundaryEnd.Arguments, tree.Root, options);
        var arg = args[options.Index];
        if (arg.StartsWith('-'))
            return new(arg == EndOfOptions ? BoundaryEnd.DoubleDash : BoundaryEnd.OtherOption, tree.Root, options);
        if (tree.Root.Subcommands.FirstOrDefault(command => IsNamed(command, arg)) is not { } subcommand)
            return new(BoundaryEnd.Program, tree.Root, options);
        if (subcommand != tree.Run && subcommand != tree.Attach)
            return new(BoundaryEnd.Subcommand, subcommand, options);

        var before = options.Given;
        options = SkipOptions(
            args, options.Index + 1, subcommand == tree.Run ? tree.RunOptions.All : [tree.AttachSession]);
        options = options with { Given = [.. before, .. options.Given] };
        if (options.Index == args.Count)
            return new(BoundaryEnd.Arguments, subcommand, options);
        arg = args[options.Index];
        if (arg == EndOfOptions)
            return new(BoundaryEnd.DoubleDash, subcommand, options);
        return new(IsNamed(tree.Help, arg) ? BoundaryEnd.OtherOption : BoundaryEnd.Program, subcommand, options);
    }

    /// <summary>Skips <paramref name="options"/>, with their values, from <paramref name="start"/>.</summary>
    /// <returns>
    /// The options skipped, and where the first argument is that isn't one of them or a value, or the count when none
    /// is.
    /// </returns>
    public static SkippedOptions SkipOptions(IReadOnlyList<string> args, int start, IReadOnlyList<Option> options)
    {
        var given = new List<Option>();
        var index = start;
        while (index < args.Count && FindOption(args[index], options) is { } found)
        {
            given.Add(found.Option);
            index++;
            var takesValue = found.Option.Arity.MaximumNumberOfValues > 0;
            if (!takesValue || found.Attached is not (null or ""))
                continue;
            if (index == args.Count)
                return new(index, given, found.Option);
            if (args[index] != EndOfOptions)
                index++;
        }
        return new(index, given, AwaitsValue: null);
    }

    /// <summary>
    /// Finds which of <paramref name="options"/> <paramref name="arg"/> is, alone or with a value after : or =.
    /// </summary>
    /// <returns>The option and the attached value (null when there's none), or null if it isn't one.</returns>
    public static FoundOption? FindOption(string arg, IReadOnlyList<Option> options)
    {
        if (options.FirstOrDefault(option => IsNamed(option, arg)) is { } exact)
            return new(exact, null);
        var split = arg.AsSpan().IndexOfAny(':', '=');
        if (split < 0)
            return null;
        var name = arg[..split];
        return options.FirstOrDefault(option => IsNamed(option, name)) is { } option
            ? new(option, arg[(split + 1)..])
            : null;
    }

    private static bool IsNamed(Option option, string arg) => option.Name == arg || option.Aliases.Contains(arg);

    public static bool IsNamed(SclCommand command, string arg) =>
        command.Name == arg || command.Aliases.Contains(arg);
}

/// <summary>
/// An option found in the arguments, with its value after : or = (possibly empty), or null when it's given without
/// one.
/// </summary>
internal sealed record FoundOption(Option Option, string? Attached);

/// <summary>The options <see cref="CommandBoundary.SkipOptions"/> skipped.</summary>
/// <param name="Index">Where the first argument after them and their values is.</param>
/// <param name="Given">The options, in order.</param>
/// <param name="AwaitsValue">The last one, when the arguments end before its value; otherwise null.</param>
internal sealed record SkippedOptions(int Index, IReadOnlyList<Option> Given, Option? AwaitsValue);

/// <summary>Where the options for running end in the arguments, and what's there.</summary>
/// <param name="End">What's there.</param>
/// <param name="Command">
/// The command there: the subcommand for <see cref="BoundaryEnd.Subcommand"/>, otherwise the one whose options were
/// skipped last (the root, run or attach).
/// </param>
/// <param name="Options">The options skipped, the root's and then run's or attach's.</param>
internal sealed record BoundaryScan(BoundaryEnd End, SclCommand Command, SkippedOptions Options)
{
    /// <summary>Gets where the argument is that <see cref="End"/> describes.</summary>
    public int Index => Options.Index;
}

/// <summary>What ends the options for running.</summary>
internal enum BoundaryEnd
{
    /// <summary>Nothing: the arguments end with them.</summary>
    Arguments,

    /// <summary>The name of the command to run.</summary>
    Program,

    /// <summary>A --: the argument after it is the name of the command to run.</summary>
    DoubleDash,

    /// <summary>A subcommand's name, other than run's and attach's.</summary>
    Subcommand,

    /// <summary>Help, version or an option Pen doesn't know, which are the parser's to judge.</summary>
    OtherOption,
}
