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
    private const string EndOfOptions = "--";

    /// <summary>Inserts -- before the command to run in <paramref name="args"/>, if there's one to mark.</summary>
    /// <returns>The arguments to parse.</returns>
    public static IReadOnlyList<string> Insert(IReadOnlyList<string> args, CommandTree tree)
    {
        var result = args.ToList();
        var index = SkipOptions(args, 0, tree.RootOptions.All);
        if (index == args.Count || args[index].StartsWith('-'))
            return result;
        if (IsNamed(tree.Run, args[index]) || IsNamed(tree.Attach, args[index]))
        {
            var options = IsNamed(tree.Run, args[index]) ? tree.RunOptions.All : [tree.AttachSession];
            index = SkipOptions(args, index + 1, options);
            if (index == args.Count || args[index] == EndOfOptions || IsNamed(tree.Help, args[index]))
                return result;
        }
        else if (tree.Root.Subcommands.Any(command => IsNamed(command, args[index])))
        {
            return result;
        }

        result.Insert(index, EndOfOptions);
        return result;
    }

    /// <summary>Skips <paramref name="options"/>, with their values, from <paramref name="start"/>.</summary>
    /// <returns>The index of the first argument that isn't one of them or a value, or the count when none is.</returns>
    private static int SkipOptions(IReadOnlyList<string> args, int start, IReadOnlyList<Option> options)
    {
        var index = start;
        while (index < args.Count && FindOption(args[index], options) is { } found)
        {
            index++;
            var takesValue = found.Option.Arity.MaximumNumberOfValues > 0;
            if (takesValue && found.Attached is null or "" && index < args.Count && args[index] != EndOfOptions)
                index++;
        }
        return index;
    }

    /// <summary>
    /// Finds which of <paramref name="options"/> <paramref name="arg"/> is, alone or with a value after : or =.
    /// </summary>
    /// <returns>The option and the attached value (null when there's none), or null if it isn't one.</returns>
    private static FoundOption? FindOption(string arg, IReadOnlyList<Option> options)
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

    private static bool IsNamed(SclCommand command, string arg) => command.Name == arg || command.Aliases.Contains(arg);

    /// <summary>
    /// An option found in the arguments, with its value after : or = (possibly empty), or null when it's
    /// given without one.
    /// </summary>
    private sealed record FoundOption(Option Option, string? Attached);
}
