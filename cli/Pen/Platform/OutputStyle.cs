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

    /// <summary>A question the user answers with a line.</summary>
    Ask,
}

/// <summary>Which escape sequence carries a desktop notification to the terminal.</summary>
internal enum NotificationKind
{
    /// <summary>OSC 777 notify, with a title and a body: Ghostty, WezTerm, kitty, foot and some VTE-based
    /// terminals.</summary>
    Osc777,

    /// <summary>OSC 9, with a body only: iTerm2, which ignores OSC 777.</summary>
    Osc9,

    /// <summary>None, only the bell: a dumb terminal (TERM=dumb) may show an escape sequence as text.</summary>
    BellOnly,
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
    private const string Cyan = "\e[36m";

    /// <summary>The indent of detail and hint lines.</summary>
    private const string Indent = "  ";

    /// <summary>The indent of a question's detail and hint lines: one space, so its choices stay short.</summary>
    private const string AskIndent = " ";

    /// <summary>The indent of lines nested under a listing's item.</summary>
    private const string NestedIndent = "    ";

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
            case MessageLevel.Ask:
                builder.Append(Paint("ask:", Cyan, color)).Append(' ');
                break;
        }

        var indent = level == MessageLevel.Ask ? AskIndent : Indent;
        builder.Append(IndentContinuations(Out.StripControls(headline), indent));
        foreach (var detail in details ?? [])
            AppendIndented(builder, Out.StripControls(detail), indent);
        if (hint is not null)
            AppendIndented(builder, "hint: " + Out.StripControls(hint), indent);
        return builder.ToString();
    }

    /// <summary>Formats the "pen: " prefix every message and prompt starts with.</summary>
    public static string FormatPrefix(bool color) => Paint("pen:", Dim, color) + " ";

    /// <summary>
    /// Formats a heading: a table header, a listing's section title or a help section title, in capitals whether or
    /// not it's colored.
    /// </summary>
    public static string FormatHeading(string text, bool color) =>
        Paint(Out.StripControls(text).ToUpperInvariant(), Cyan, color);

    /// <summary>
    /// Formats a table: the header row (unless <paramref name="showHeader"/> is false) in the heading style, then
    /// one line per row. No newline follows the last line.
    /// </summary>
    /// <param name="header">The column names. They count towards the widths even when left out.</param>
    /// <param name="rows">The rows, each with a cell per column.</param>
    /// <param name="separator">
    /// What goes between cells. A tab leaves the cells as they are, so the rows stay parseable; anything else pads
    /// each cell but the last to its column's width, with no trailing spaces.
    /// </param>
    /// <param name="showHeader">Whether the header row is shown.</param>
    /// <param name="color">Whether the header row is styled.</param>
    /// <remarks>
    /// Each cell is escaped (<see cref="Out.Field"/>), which leaves escaped text as it is, so no cell can add a column
    /// or a line.
    /// </remarks>
    public static string FormatTable(
        IReadOnlyList<string> header,
        IReadOnlyList<IReadOnlyList<string>> rows,
        string separator,
        bool showHeader,
        bool color)
    {
        IReadOnlyList<string> headerCells = [.. header.Select(name => name.ToUpperInvariant())];
        List<IReadOnlyList<string>> cells =
            [.. rows.Prepend(headerCells).Select(row => row.Select(Out.Field).ToList())];
        var lines = separator == "\t"
            ? [.. cells.Select(row => string.Join(separator, row))]
            : AlignColumns(cells, separator);
        if (!showHeader)
            return string.Join('\n', lines.Skip(1));
        lines[0] = Paint(lines[0], Cyan, color);
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Formats a listing: each section's title in the heading style, then its note as it is, then its items indented
    /// 2 spaces with their
    /// columns aligned, and the lines nested under an item indented 4. A blank line goes between sections, and no
    /// newline follows the last line.
    /// </summary>
    /// <remarks>
    /// Each part is sanitized first. A newline within an item or a nested line continues at the nested indent, so no
    /// part can start a line of its own. No line ends in whitespace.
    /// </remarks>
    public static string FormatListing(IReadOnlyList<ListingSection> sections, bool color)
    {
        var lines = new List<string>();
        foreach (var section in sections)
        {
            if (lines.Count > 0)
                lines.Add("");
            if (section.Title is not null)
            {
                lines.AddRange(Out.StripControls(section.Title).ToUpperInvariant().Split('\n')
                    .Select(line => Paint(line.TrimEnd(), Cyan, color)));
            }
            if (section.Note is not null)
                lines.Add(Out.StripControls(section.Note));
            List<IReadOnlyList<string>> columns =
                [.. section.Items.Select(item => item.Columns.Select(CleanListingPart).ToList())];
            var aligned = AlignColumns(columns, Indent);
            for (var i = 0; i < section.Items.Count; i++)
            {
                lines.Add(Indent + aligned[i]);
                foreach (var nested in section.Items[i].Nested ?? [])
                    lines.Add(NestedIndent + CleanListingPart(nested));
            }
        }
        return string.Join('\n', lines.SelectMany(line => line.Split('\n')).Select(line => line.TrimEnd()));
    }

    /// <summary>Joins each row's cells with <paramref name="separator"/>, padding all but a row's last cell.</summary>
    /// <returns>One line per row, with no trailing whitespace.</returns>
    /// <remarks>A column's width is the widest of its cells that another cell follows.</remarks>
    private static List<string> AlignColumns(List<IReadOnlyList<string>> rows, string separator)
    {
        var columnCount = rows.Count == 0 ? 0 : rows.Max(row => row.Count);
        var widths = Enumerable.Range(0, columnCount)
            .Select(i => rows.Where(row => i < row.Count - 1).Select(row => row[i].Length).DefaultIfEmpty(0).Max())
            .ToArray();
        return
        [
            .. rows.Select(row => string.Join(
                separator, row.Select((cell, i) => i < row.Count - 1 ? cell.PadRight(widths[i]) : cell)).TrimEnd()),
        ];
    }

    /// <summary>The most characters of a name a desktop notification carries
    /// (<see cref="FormatNotificationName"/>).</summary>
    public const int MaxNotificationNameLength = 64;

    /// <summary>
    /// Chooses the notification a terminal shows: the bell alone for a dumb terminal, OSC 9 for iTerm2, which ignores
    /// OSC 777, and OSC 777 for any other, never both, since a terminal that knows both would show two.
    /// </summary>
    /// <param name="termProgram">TERM_PROGRAM, or null when it's unset.</param>
    /// <param name="lcTerminal">LC_TERMINAL, or null when it's unset: iTerm2 sets it, and ssh passes it on.</param>
    /// <param name="term">TERM, or null when it's unset.</param>
    public static NotificationKind ChooseNotification(string? termProgram, string? lcTerminal, string? term)
    {
        if (term == "dumb")
            return NotificationKind.BellOnly;
        return termProgram == "iTerm.app" || lcTerminal == "iTerm2" ? NotificationKind.Osc9 : NotificationKind.Osc777;
    }

    /// <summary>
    /// Formats a desktop notification for the terminal, followed by a bell: OSC 777 notify with the title and body,
    /// or OSC 9 with "title: body", or the bell alone. Terminals that don't know the sequence ignore it.
    /// </summary>
    /// <param name="title">The notification's title.</param>
    /// <param name="body">The notification's text.</param>
    /// <param name="kind">The sequence that carries it.</param>
    /// <param name="inTmux">Whether it's written inside tmux, which drops an OSC it doesn't know: the sequence is
    /// wrapped in tmux's passthrough (<c>ESC P tmux; … ESC \</c>, each ESC within doubled), which tmux lets through
    /// only with its allow-passthrough option on. The bell stays outside, for tmux to handle itself.</param>
    /// <remarks>
    /// Both parts lose every control character (<see cref="Out.IsControl"/>, newlines and tabs included), so neither
    /// can end the sequence or start another, and each ';' becomes ',', since it separates OSC 777's fields; with no
    /// ';' left, an OSC 9 text can't start with a digit and ';', which some terminals read as an OSC 9 subcommand.
    /// A BEL ends the sequence, and the last BEL rings the bell.
    /// </remarks>
    public static string FormatNotification(string title, string body, NotificationKind kind, bool inTmux)
    {
        var sequence = kind switch
        {
            NotificationKind.BellOnly => "",
            NotificationKind.Osc9 => $"\e]9;{CleanNotificationPart(title)}: {CleanNotificationPart(body)}\a",
            _ => $"\e]777;notify;{CleanNotificationPart(title)};{CleanNotificationPart(body)}\a",
        };
        if (inTmux && sequence.Length > 0)
            sequence = "\ePtmux;" + sequence.Replace("\e", "\e\e", StringComparison.Ordinal) + "\e\\";
        return sequence + "\a";
    }

    /// <summary>
    /// Formats a name for a notification's text: sanitized as <see cref="FormatNotification"/> sanitizes its parts,
    /// then cut to <see cref="MaxNotificationNameLength"/> characters, ending in "…" when it was cut.
    /// </summary>
    public static string FormatNotificationName(string name)
    {
        var clean = CleanNotificationPart(name);
        if (clean.Length <= MaxNotificationNameLength)
            return clean;
        var keep = MaxNotificationNameLength - 1;
        // A surrogate pair is never split.
        if (char.IsHighSurrogate(clean[keep - 1]))
            keep--;
        return clean[..keep] + "…";
    }

    /// <summary>Removes every control character from a notification's part and replaces each ';' with ','.</summary>
    private static string CleanNotificationPart(string part)
    {
        var builder = new StringBuilder(part.Length);
        foreach (var character in part)
        {
            if (!Out.IsControl(character))
                builder.Append(character == ';' ? ',' : character);
        }

        return builder.ToString();
    }

    /// <summary>Sanitizes a part of a listing item, indenting any line within it to the nested indent.</summary>
    private static string CleanListingPart(string part) =>
        Out.StripControls(part).Replace("\n", "\n" + NestedIndent, StringComparison.Ordinal);

    private static string Paint(string text, string style, bool color) => color ? style + text + Reset : text;

    /// <summary>Appends a line indented by <paramref name="indent"/>, with any line within it indented too.</summary>
    private static void AppendIndented(StringBuilder builder, string line, string indent) =>
        builder.Append('\n').Append(indent).Append(IndentContinuations(line, indent));

    /// <summary>Indents each line within <paramref name="text"/> after its first by <paramref name="indent"/>.
    /// </summary>
    private static string IndentContinuations(string text, string indent) =>
        text.Replace("\n", "\n" + indent, StringComparison.Ordinal);
}
