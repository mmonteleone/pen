using System.Text;
using Pen.Shared.Text;

namespace Pen.Platform;

/// <summary>Writes messages to stderr, and Pen's own stdout, sanitized.</summary>
/// <remarks>
/// Writes never throw: after a hangup the terminal is gone, and the end-of-session path must still run to completion.
/// Everything is sanitized on the way out (<see cref="StripControls"/>), since messages carry names and text the agent
/// chose, and those could otherwise rewrite the terminal, including erasing a warning. Styling comes after sanitizing
/// (<see cref="OutputStyle"/>), so the only escape sequences that reach the terminal are Pen's own.
/// Color is off until <see cref="DetectTerminals"/> turns it on for a stream, so output is the same in tests.
/// </remarks>
internal static class Out
{
    /// <summary>Gets whether stdout is a terminal, as found when Pen started.</summary>
    internal static bool StdoutIsTerminal { get; private set; }

    /// <summary>Gets whether stderr is a terminal, as found when Pen started.</summary>
    internal static bool StderrIsTerminal { get; private set; }

    /// <summary>Gets whether what Pen writes to stdout is styled.</summary>
    internal static bool StdoutColor { get; private set; }

    /// <summary>Gets whether what Pen writes to stderr is styled.</summary>
    internal static bool StderrColor { get; private set; }

    /// <summary>Gets the desktop notification stderr's terminal is sent (<see cref="Notify"/>).</summary>
    internal static NotificationKind Notification { get; private set; }

    /// <summary>Gets whether the notification goes through tmux (<see cref="Notify"/>).</summary>
    internal static bool NotificationInTmux { get; private set; }

    /// <summary>Decides once, at start-up, which streams are terminals and get color.</summary>
    public static void DetectTerminals()
    {
        var (noColor, term) = HostEnv.ReadColorEnvironment();
        UseTerminals(Native.IsATty(1), Native.IsATty(2), noColor, term);
        var (termProgram, lcTerminal) = HostEnv.ReadTerminalProgram();
        UseNotification(OutputStyle.ChooseNotification(termProgram, lcTerminal, term), HostEnv.ReadInTmux());
    }

    /// <summary>Records which desktop notification stderr's terminal is sent, and whether it goes through tmux.
    /// </summary>
    internal static void UseNotification(NotificationKind kind, bool inTmux)
    {
        Notification = kind;
        NotificationInTmux = inTmux;
    }

    /// <summary>Records which streams are terminals and, from those and the environment, which get color.</summary>
    /// <param name="stdoutIsTerminal">Whether stdout is a terminal.</param>
    /// <param name="stderrIsTerminal">Whether stderr is a terminal.</param>
    /// <param name="noColor">NO_COLOR, or null when it's unset.</param>
    /// <param name="term">TERM, or null when it's unset.</param>
    internal static void UseTerminals(bool stdoutIsTerminal, bool stderrIsTerminal, string? noColor, string? term)
    {
        StdoutIsTerminal = stdoutIsTerminal;
        StderrIsTerminal = stderrIsTerminal;
        StdoutColor = OutputStyle.UsesColor(stdoutIsTerminal, noColor, term);
        StderrColor = OutputStyle.UsesColor(stderrIsTerminal, noColor, term);
    }

    /// <summary>Writes "pen: error: headline" to stderr, then its details and hint.</summary>
    public static void Error(string headline, IReadOnlyList<string>? details = null, string? hint = null) =>
        WriteMessage(MessageLevel.Error, headline, details, hint);

    /// <summary>Writes "pen: warning: headline" to stderr, then its details and hint.</summary>
    public static void Warning(string headline, IReadOnlyList<string>? details = null, string? hint = null) =>
        WriteMessage(MessageLevel.Warning, headline, details, hint);

    /// <summary>Writes "pen: headline" to stderr, then its details and hint.</summary>
    public static void Note(string headline, IReadOnlyList<string>? details = null, string? hint = null) =>
        WriteMessage(MessageLevel.Note, headline, details, hint);

    /// <summary>Writes "pen: ask: headline" to stderr, then its details and hint: a question answered with a line.
    /// </summary>
    public static void Ask(string headline, IReadOnlyList<string>? details = null, string? hint = null) =>
        WriteMessage(MessageLevel.Ask, headline, details, hint);

    /// <summary>Writes <paramref name="message"/> to stderr as a warning.</summary>
    public static void Warning(MessageParts message) => Warning(message.Headline, message.Details, message.Hint);

    /// <summary>Writes <paramref name="message"/> to stderr as a note.</summary>
    public static void Note(MessageParts message) => Note(message.Headline, message.Details, message.Hint);

    /// <summary>
    /// Writes "pen: headline" to stderr, then its hint, while a session's agent has the terminal, on lines of its own
    /// that start at the left edge (<see cref="WriteBesideAgent"/>).
    /// </summary>
    public static void NoteBesideAgent(string headline, string? hint = null) =>
        WriteBesideAgent(MessageLevel.Note, headline, hint);

    /// <summary>
    /// Writes "pen: error: headline" to stderr, then its hint, while a session's agent has the terminal, as
    /// <see cref="NoteBesideAgent"/> does.
    /// </summary>
    public static void ErrorBesideAgent(string headline, string? hint = null) =>
        WriteBesideAgent(MessageLevel.Error, headline, hint);

    /// <summary>Writes "pen: message" as a line to stderr: a note.</summary>
    public static void WriteLine(string message) => Note(message);

    /// <summary>Writes a line to stderr verbatim but sanitized: no prefix, indent or style.</summary>
    /// <remarks>Only for passing through output Pen didn't write, such as Docker's build lines.</remarks>
    public static void WriteRaw(string message) => WriteStderrLine(StripControls(message));

    /// <summary>Writes text to stdout, as given: no newline is added.</summary>
    public static void WriteStdout(string text) => WriteToStdout(StripControls(text));

    /// <summary>
    /// Writes a table to stdout (<see cref="OutputStyle.FormatTable"/>), its header row styled when stdout is: in
    /// columns aligned with spaces on a terminal, otherwise with its cells separated by tabs, so each line splits
    /// cleanly.
    /// </summary>
    /// <param name="header">The column names, which count towards the widths even when left out.</param>
    /// <param name="rows">The rows, each with a cell per column.</param>
    /// <param name="showHeader">Whether the header row is shown: false for --no-header.</param>
    public static void WriteTable(
        IReadOnlyList<string> header,
        IReadOnlyList<IReadOnlyList<string>> rows,
        bool showHeader)
    {
        var separator = StdoutIsTerminal ? "  " : "\t";
        var table = OutputStyle.FormatTable(header, rows, separator, showHeader, StdoutColor);
        if (table.Length > 0)
            WriteToStdout(table + "\n");
    }

    /// <summary>
    /// Writes a listing (<see cref="OutputStyle.FormatListing"/>) to stdout, or to stderr when it comes before a
    /// prompt, its titles styled when that stream is.
    /// </summary>
    /// <remarks>An empty listing writes nothing.</remarks>
    public static void WriteListing(IReadOnlyList<ListingSection> sections, bool toStderr = false)
    {
        var listing = OutputStyle.FormatListing(sections, toStderr ? StderrColor : StdoutColor);
        if (listing.Length == 0)
            return;
        if (toStderr)
            WriteStderrLine(listing);
        else
            WriteToStdout(listing + "\n");
    }

    /// <summary>
    /// Checks whether text written to <paramref name="output"/> is styled: only when that's the process's stdout
    /// and <see cref="StdoutColor"/> is on.
    /// </summary>
    public static bool UsesColor(TextWriter output) => output == Console.Out && StdoutColor;

    /// <summary>
    /// Reads the terminal's width when <paramref name="output"/> is the process's stdout and that goes to one
    /// (<see cref="StdoutIsTerminal"/>), otherwise null.
    /// </summary>
    public static int? ReadTerminalWidth(TextWriter output)
    {
        if (output != Console.Out || !StdoutIsTerminal)
            return null;
        try
        {
            return Console.WindowWidth;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// Checks whether a terminal could act on this character: C0, DEL, C1, or one that reorders or breaks lines.
    /// </summary>
    internal static bool IsControl(char character) => Fields.IsControl(character);

    /// <summary>Removes a whole message's control characters. Its own newlines and tabs stay.</summary>
    internal static string StripControls(string text)
    {
        if (!text.Any(c => IsControl(c) && c is not ('\n' or '\t')))
            return text;
        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (!IsControl(character) || character is '\n' or '\t')
                builder.Append(character);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Formats a value the agent can influence (a path, branch, host, subject) for putting in a message: control
    /// characters show as escapes, newlines among them.
    /// </summary>
    /// <remarks>
    /// The escapes mean the value can't forge a line of Pen's output. Not for text a shell will read, which has to keep
    /// the real name.
    /// </remarks>
    public static string Field(string value) => Fields.Escape(value);

    /// <summary>Describes an exception for the user, on one line.</summary>
    /// <remarks>
    /// The AOT build (UseSystemResourceKeys) has framework exceptions' messages as raw resource keys, so only Pen's own
    /// are shown as they are. A <see cref="PenException"/>'s details follow its message, joined with "; ", and its
    /// hint follows in parentheses, so nothing it says is lost; to keep them as lines, pass them on instead.
    /// </remarks>
    public static string Describe(Exception exception) => exception switch
    {
        PenException penException => DescribeOnOneLine(penException),
        UnauthorizedAccessException denied => DescribePermissionDenied(denied),
        _ => exception.GetType().Name,
    };

    /// <summary>Joins a <see cref="PenException"/>'s message, details and hint into one line.</summary>
    private static string DescribeOnOneLine(PenException exception)
    {
        var text = exception.Message;
        if (exception.Details is { Count: > 0 } details)
        {
            var joined = string.Join("; ", details.Select(detail => detail.Trim()));
            text += text.EndsWith(':') ? " " + joined : ": " + joined;
        }
        return exception.Hint is { } hint ? $"{text} ({hint})" : text;
    }

    /// <summary>Describes a permission error for the user: the path, when it names one.</summary>
    /// <remarks>
    /// The exception's own text can't be shown, since the AOT build (UseSystemResourceKeys) has it as
    /// "UnauthorizedAccess_IODenied_Path, /the/path".
    /// </remarks>
    public static string DescribePermissionDenied(UnauthorizedAccessException exception)
    {
        var pathStart = exception.Message.IndexOf('/', StringComparison.Ordinal);
        if (pathStart < 0)
            return "permission denied";
        var path = exception.Message[pathStart..].Replace("' is denied.", "", StringComparison.Ordinal);
        return $"permission denied: {Field(path)}";
    }

    /// <summary>
    /// Rings the terminal's bell and sends a desktop notification (<see cref="OutputStyle.FormatNotification"/>, of
    /// the <see cref="Notification"/> kind, through tmux when <see cref="NotificationInTmux"/>), when stderr is a
    /// terminal; otherwise writes nothing.
    /// </summary>
    /// <remarks>NO_COLOR doesn't turn it off: a terminal that doesn't know the notification ignores it. TERM=dumb
    /// leaves only the bell (<see cref="NotificationKind.BellOnly"/>).</remarks>
    public static void Notify(string title, string body)
    {
        if (StderrIsTerminal)
            WritePrompt(OutputStyle.FormatNotification(title, body, Notification, NotificationInTmux));
    }

    /// <summary>Writes a question to stderr, with the cursor left after it.</summary>
    public static void Prompt(string question) => WritePrompt(StripControls(question));

    /// <summary>Asks "pen: question [y/N]" and reads the answer from <paramref name="answers"/>.</summary>
    /// <returns>True only for y or yes.</returns>
    /// <remarks>
    /// When the answers don't come from a terminal the answer is echoed, so the transcript reads like an
    /// interactive one.
    /// </remarks>
    public static bool Confirm(string question, Answers answers)
    {
        WritePrompt(OutputStyle.FormatPrefix(StderrColor) + StripControls(question) + " [y/N] ");
        string? answer;
        try
        {
            answer = answers.Input.ReadLine();
        }
        catch (IOException)
        {
            answer = null;
        }
        if (!answers.IsTerminal)
            WriteRaw(answer ?? "");
        return IsYes(answer);
    }

    /// <summary>Checks whether an answer is y or yes, ignoring case and surrounding spaces.</summary>
    internal static bool IsYes(string? answer) => answer?.Trim().ToLowerInvariant() is "y" or "yes";

    private static void WriteMessage(
        MessageLevel level, string headline, IReadOnlyList<string>? details, string? hint) =>
        WriteStderrLine(OutputStyle.FormatMessage(level, headline, details, hint, StderrColor));

    /// <summary>
    /// Writes a message while compose run has the terminal in raw mode, which moves down a line at a newline without
    /// going back to the left edge: on a terminal, each line ends with a carriage return too, and the message starts
    /// on a line of its own, below whatever the agent was drawing.
    /// </summary>
    private static void WriteBesideAgent(MessageLevel level, string headline, string? hint)
    {
        var text = OutputStyle.FormatMessage(level, headline, null, hint, StderrColor);
        WriteStderrLine(StderrIsTerminal ? "\r\n" + text.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r" : text);
    }

    /// <summary>Writes a line to stderr as given.</summary>
    /// <param name="text">Already sanitized, with only Pen's own escape sequences added.</param>
    private static void WriteStderrLine(string text)
    {
        try
        {
            Console.Error.WriteLine(text);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Writes text to stdout as given.</summary>
    /// <param name="text">Already sanitized, with only Pen's own escape sequences added.</param>
    private static void WriteToStdout(string text)
    {
        try
        {
            Console.Out.Write(text);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Writes a question to stderr as given, with the cursor left after it.</summary>
    /// <param name="text">Already sanitized, with only Pen's own escape sequences added.</param>
    private static void WritePrompt(string text)
    {
        try
        {
            Console.Error.Write(text);
            Console.Error.Flush();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
