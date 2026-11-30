using System.Text;

namespace Pen.Platform;

/// <summary>How much a message on stderr asks of the user.</summary>
internal enum MessageLevel
{
    /// <summary>Something the user asked for didn't happen.</summary>
    Error,

    /// <summary>What was asked for happened, with a risk the user should know about.</summary>
    Warning,

    /// <summary>Information only.</summary>
    Note,
}

/// <summary>Formats Pen's messages and headings, with or without color: pure, so tests need no terminal.</summary>
/// <remarks>
/// Every part is sanitized (<see cref="Out.StripControls"/>) before any escape sequence is added, so the only
/// sequences in the result are these. Color goes on labels and headings only, never on message text.
/// </remarks>
internal static class OutputStyle
{
    private const string Reset = "\e[0m";
    private const string Red = "\e[31m";
    private const string Yellow = "\e[33m";
    private const string Dim = "\e[2m";
    private const string BoldCyan = "\e[1;36m";

    /// <summary>The indent of detail and hint lines.</summary>
    private const string Indent = "  ";

    /// <summary>Decides whether a stream gets color.</summary>
    /// <param name="isTerminal">Whether the stream is a terminal.</param>
    /// <param name="noColor">NO_COLOR, or null when it's unset: any non-empty value turns color off.</param>
    /// <param name="term">TERM, or null when it's unset: dumb turns color off, unset leaves it on.</param>
    public static bool UsesColor(bool isTerminal, string? noColor, string? term) =>
        isTerminal && string.IsNullOrEmpty(noColor) && term != "dumb";

    /// <summary>
    /// Formats a message: the labelled headline, then each detail and the hint (after "hint: ") on their own lines,
    /// indented 2 spaces. No newline follows the last line.
    /// </summary>
    /// <remarks>
    /// A newline inside any part is followed by the indent too, so no part can start a line of its own that could read
    /// as one of Pen's messages.
    /// </remarks>
    public static string FormatMessage(
        MessageLevel level, string headline, IReadOnlyList<string>? details, string? hint, bool color)
    {
        var builder = new StringBuilder(FormatPrefix(color));
        switch (level)
        {
            case MessageLevel.Error:
                builder.Append(Paint("error:", Red, color)).Append(' ');
                break;
            case MessageLevel.Warning:
                builder.Append(Paint("warning:", Yellow, color)).Append(' ');
                break;
        }

        builder.Append(IndentContinuations(Out.StripControls(headline)));
        foreach (var detail in details ?? [])
            AppendIndented(builder, Out.StripControls(detail));
        if (hint is not null)
            AppendIndented(builder, "hint: " + Out.StripControls(hint));
        return builder.ToString();
    }

    /// <summary>Formats the "pen: " prefix every message and prompt starts with.</summary>
    public static string FormatPrefix(bool color) => Paint("pen:", Dim, color) + " ";

    /// <summary>Formats a heading: a table header, a listing's section title or a help section title.</summary>
    public static string FormatHeading(string text, bool color) => Paint(Out.StripControls(text), BoldCyan, color);

    private static string Paint(string text, string style, bool color) => color ? style + text + Reset : text;

    /// <summary>Appends a line indented 2 spaces, with any line within it indented too.</summary>
    private static void AppendIndented(StringBuilder builder, string line) =>
        builder.Append('\n').Append(Indent).Append(IndentContinuations(line));

    /// <summary>Indents each line within <paramref name="text"/> after its first by 2 spaces.</summary>
    private static string IndentContinuations(string text) =>
        text.Replace("\n", "\n" + Indent, StringComparison.Ordinal);
}
