using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Pen.Shared.Git;

/// <summary>
/// Checks what a file in a git dir holds, for the files Git runs something from or a shell prompt prints.
/// </summary>
/// <remarks>
/// Each rule lets through what Git writes and refuses what would run a program on the host when a paused operation
/// continues there, or what a prompt can't print safely. Every file is hostile input. What Git does with each file was
/// checked against git 2.56.
/// </remarks>
internal static class ContentRules
{
    private static readonly HashSet<string> StockStrategies = new(StringComparer.Ordinal)
    {
        "ort", "recursive", "resolve", "octopus", "ours", "subtree"
    };

    /// <summary>The actions git apply's --whitespace takes.</summary>
    private static readonly HashSet<string> WhitespaceActions = new(StringComparer.Ordinal)
    {
        "nowarn", "warn", "fix", "error", "error-all", "strip"
    };

    /// <summary>The git apply options without a value that git am and rebase write, negated ones included.</summary>
    private static readonly HashSet<string> ApplyFlags = new(StringComparer.Ordinal)
    {
        "--ignore-whitespace", "--ignore-space-change", "--reject",
        "--no-ignore-whitespace", "--no-ignore-space-change", "--no-reject"
    };

    /// <summary>What git's config parser and its trims count as whitespace, unlike .NET's Trim.</summary>
    private static readonly char[] GitSpace = [' ', '\t', '\n', '\r'];

    /// <summary>What a file has to hold.</summary>
    private enum Rule
    {
        None,
        NoExecLines,
        StockStrategy,
        StockSequencerStrategy,
        StockApplyOptions,
        HeadName,
        Count,
        Head,
    }

    /// <summary>Tells whether a file in a git dir has a rule for what it holds.</summary>
    /// <param name="path">The file, relative to the git dir, with '/' between components.</param>
    public static bool HasRule(string path) => FindRule(path) is not Rule.None;

    /// <summary>Tells whether a file in a git dir may hold <paramref name="content"/>.</summary>
    /// <param name="path">The file, relative to the git dir, with '/' between components.</param>
    /// <param name="content">Everything the file will hold once the write or rename is done.</param>
    /// <param name="refusal">Why it may not, worded to follow the file's path.</param>
    /// <returns>True for a file with no rule, or whose content its rule allows.</returns>
    public static bool IsAllowed(string path, ReadOnlySpan<byte> content, [NotNullWhen(false)] out string? refusal)
    {
        refusal = FindRule(path) switch
        {
            Rule.NoExecLines when ExecLines(Encoding.UTF8.GetString(content)).Count > 0 =>
                "holds an exec line, which continuing the operation on the host would run there",
            Rule.StockStrategy when !IsStrategyFile(content) =>
                "names a merge strategy that isn't one of git's own, which git runs as a program",
            Rule.StockSequencerStrategy when StrategyLines(Encoding.UTF8.GetString(content)).Count > 0 =>
                "names a merge strategy that isn't one of git's own, which git runs as a program",
            Rule.StockApplyOptions when !IsApplyOptionsFile(content) =>
                "holds git apply options beyond whitespace, context, path depth and rejects, and some write any file",
            Rule.HeadName when !IsHeadName(content) => "isn't a ref name, and shell prompts print it",
            Rule.Count when !IsCount(content) => "isn't a number, and shell prompts print it",
            Rule.Head when !IsHead(content) => "isn't a ref or object name, and shell prompts print it",
            _ => null,
        };
        return refusal is null;
    }

    /// <summary>Finds the rule for a file in a git dir.</summary>
    /// <remarks>
    /// Case is ignored, since on a case-insensitive file system "rebase-merge/DONE" is rebase-merge/done. Every name
    /// here is ASCII, and callers must refuse non-ASCII names at the git dir's root and in rebase-merge, rebase-apply
    /// and sequencer: APFS also folds a long s (U+017F) or an "st" ligature (U+FB06) onto ASCII, which lowercasing
    /// doesn't.
    /// </remarks>
    private static Rule FindRule(string path) => path.ToLowerInvariant() switch
    {
        "rebase-merge/git-rebase-todo" or "rebase-merge/git-rebase-todo.backup" or "rebase-merge/done"
            or "sequencer/todo" or "sequencer/done" => Rule.NoExecLines,
        "rebase-merge/strategy" => Rule.StockStrategy,
        "sequencer/opts" => Rule.StockSequencerStrategy,
        "rebase-apply/apply-opt" => Rule.StockApplyOptions,
        "rebase-merge/head-name" or "rebase-apply/head-name" => Rule.HeadName,
        "rebase-merge/msgnum" or "rebase-merge/end" or "rebase-merge/next" or "rebase-merge/last"
            or "rebase-apply/msgnum" or "rebase-apply/end" or "rebase-apply/next" or "rebase-apply/last" => Rule.Count,
        "head" => Rule.Head,
        _ => Rule.None,
    };

    /// <summary>Tells whether a strategy is one git runs itself rather than as a program.</summary>
    internal static bool IsStockStrategy(string strategy) => StockStrategies.Contains(strategy);

    /// <summary>
    /// Tells whether a state file holds git's msgnum, end, next or last: a decimal number and a newline.
    /// </summary>
    /// <remarks>Digits and line ends alone can't expand, whatever else is odd about them.</remarks>
    internal static bool IsCount(ReadOnlySpan<byte> content) => !content.ContainsAnyExcept("0123456789\n\r"u8);

    /// <summary>
    /// Tells whether a state file holds what git writes as head-name: "detached HEAD", or the ref being rebased with
    /// a newline. Empty passes too.
    /// </summary>
    /// <remarks>
    /// Empty can't expand. A ref name may hold "$(cmd)", which the prompt protects from expansion, so this can only
    /// rule out what git couldn't have written.
    /// </remarks>
    internal static bool IsHeadName(ReadOnlySpan<byte> content)
    {
        var value = Encoding.Latin1.GetString(content).TrimEnd('\n', '\r');
        return value.Length == 0
            || value == "detached HEAD"
            || (value.StartsWith("refs/", StringComparison.Ordinal) && IsRefName(value));
    }

    /// <summary>Tells whether git's check_refname_format with no flags accepts a name, on one char per byte.</summary>
    internal static bool IsRefName(string name)
    {
        if (name == "@" || name.EndsWith('.'))
            return false;
        var parts = name.Split('/');
        return parts.Length >= 2 && parts.All(IsRefNameComponent);
    }

    private static bool IsRefNameComponent(string part)
    {
        if (part.Length == 0 || part[0] == '.' || part.EndsWith(".lock", StringComparison.Ordinal))
            return false;
        if (part.Contains("..", StringComparison.Ordinal) || part.Contains("@{", StringComparison.Ordinal))
            return false;
        return !part.Any(c => c is < ' ' or '\x7f' or ' ' or '*' or ':' or '?' or '[' or '\\' or '^' or '~');
    }

    /// <summary>
    /// Tells whether HEAD holds what git writes there: "ref: " and a ref name, or an object ID in lowercase hex, then
    /// a newline.
    /// </summary>
    /// <remarks>
    /// The ref must be under refs/, as git requires of HEAD. An ID is 40 or 64 digits, since the object format isn't
    /// known here. Prompts print what follows "ref: refs/heads/", which a legal ref name keeps safe as head-name does.
    /// </remarks>
    private static bool IsHead(ReadOnlySpan<byte> content)
    {
        if (content.IsEmpty || content[^1] != (byte)'\n')
            return false;
        var value = Encoding.Latin1.GetString(content[..^1]);
        if (value.StartsWith("ref: refs/", StringComparison.Ordinal))
            return IsRefName(value["ref: ".Length..]);
        return value.Length is 40 or 64 && value.All(char.IsAsciiHexDigitLower);
    }

    /// <summary>Tells whether rebase-merge/strategy names one of git's own strategies, or none.</summary>
    /// <remarks>
    /// Git runs any other strategy as a program named git-merge-&lt;strategy&gt;, and "x/../evil" reaches a planted
    /// file through a directory named git-merge-x. Git reads the file as one line, dropping a final newline and a
    /// carriage return before it, so whatever else is left is what it would run.
    /// </remarks>
    private static bool IsStrategyFile(ReadOnlySpan<byte> content)
    {
        if (content.EndsWith("\n"u8))
            content = content.EndsWith("\r\n"u8) ? content[..^2] : content[..^1];
        return content.IsEmpty || IsStockStrategy(Encoding.Latin1.GetString(content));
    }

    /// <summary>
    /// Tells whether rebase-apply/apply-opt holds only git apply's options for whitespace, context, path depth and
    /// rejects, as git am and git rebase write them.
    /// </summary>
    /// <remarks>
    /// Git passes the file's options to git apply, where --build-fake-ancestor writes any file and --directory and
    /// --unsafe-paths change where it writes. Git am also writes --directory, --include and --exclude here, which are
    /// refused too. Git writes each option single-quoted, and the file empty when there are none.
    /// </remarks>
    private static bool IsApplyOptionsFile(ReadOnlySpan<byte> content) =>
        TryReadApplyOptions(content, out var options) && options.All(IsStockApplyOption);

    private static bool IsStockApplyOption(string option)
    {
        if (ApplyFlags.Contains(option))
            return true;
        if (option.StartsWith("--whitespace=", StringComparison.Ordinal))
            return WhitespaceActions.Contains(option["--whitespace=".Length..]);
        return option.Length > 2
            && (option.StartsWith("-C", StringComparison.Ordinal) || option.StartsWith("-p", StringComparison.Ordinal))
            && !option.AsSpan(2).ContainsAnyExceptInRange('0', '9');
    }

    /// <summary>Splits rebase-apply/apply-opt into the arguments git reads from it.</summary>
    /// <remarks>
    /// As git am does: whitespace trimmed from both ends, then single-quoted words between whitespace, where '\''
    /// and '\!' between quoted parts stand for ' and !. Anything else fails, as in git. Git stops at a NUL and this
    /// doesn't, which only refuses more. Each byte is one char, so non-ASCII matches no option.
    /// </remarks>
    /// <returns>False if git couldn't parse the file either.</returns>
    internal static bool TryReadApplyOptions(ReadOnlySpan<byte> content, out IReadOnlyList<string> options)
    {
        var found = new List<string>();
        options = found;
        var text = Encoding.Latin1.GetString(content).Trim(GitSpace);
        var at = 0;
        while (at < text.Length)
        {
            if (text[at] != '\'')
                return false;
            var word = new StringBuilder();
            at++;
            while (true)
            {
                if (at == text.Length)
                    return false;
                var c = text[at++];
                if (c != '\'')
                {
                    word.Append(c);
                    continue;
                }
                if (at + 2 < text.Length && text[at] == '\\' && text[at + 1] is '\'' or '!' && text[at + 2] == '\'')
                {
                    word.Append(text[at + 1]);
                    at += 3;
                    continue;
                }
                break;
            }
            found.Add(word.ToString());
            if (at == text.Length)
                break;
            if (!GitSpace.Contains(text[at]))
                return false;
            while (at < text.Length && GitSpace.Contains(text[at]))
                at++;
        }
        return true;
    }

    /// <summary>Finds the lines git parses as exec, without their leading blanks.</summary>
    /// <remarks>
    /// "exec" or "x", case-sensitive, after any spaces and tabs, then a space, tab, CR or the line's end. Comments
    /// need no case of their own: with core.commentChar set to "x", git drops "x touch f" as a comment from the list
    /// its editor returns but runs it from a todo it continues, and this finds it either way. git stops at a NUL and
    /// this doesn't, which only finds more.
    /// </remarks>
    internal static IReadOnlyList<string> ExecLines(string text)
    {
        var found = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimStart(' ', '\t');
            if (line.EndsWith('\r'))
                line = line[..^1];
            if (IsCommand(line, "exec") || IsCommand(line, "x"))
                found.Add(line);
        }
        return found;
    }

    private static bool IsCommand(string line, string name) =>
        line.StartsWith(name, StringComparison.Ordinal)
        && (line.Length == name.Length || line[name.Length] is ' ' or '\t' or '\r' or '\0');

    /// <summary>Finds the lines of sequencer/opts that could set a strategy other than git's own.</summary>
    /// <remarks>
    /// Only the plain form git writes passes. Any other line that could hold a strategy key is found, comments and
    /// other spellings included, rather than parsed the way git might not. The value after a plain key can't hold
    /// one, so isn't searched. A key can't span lines, so each mention is on the line found. Only the
    /// whitespace git's config parser skips is trimmed, so "ort" followed by a no-break space, which git runs as a
    /// program, is found.
    /// </remarks>
    internal static IReadOnlyList<string> StrategyLines(string text)
    {
        var found = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim(GitSpace);
            if (MentionsStrategy(KeyPart(line)) && !IsStockStrategyLine(line))
                found.Add(line);
        }
        return found;
    }

    /// <summary>The part of a trimmed line of sequencer/opts that git could parse as a key.</summary>
    /// <remarks>
    /// A line that starts with a key, then spaces or tabs and '=', holds that one key: git reads the rest of it as the
    /// key's value, or the whole line as a value a backslash continued. Any other line is searched whole, a section
    /// header with a key after it included.
    /// </remarks>
    private static string KeyPart(string line)
    {
        var keyEnd = 0;
        while (keyEnd < line.Length && (char.IsAsciiLetterOrDigit(line[keyEnd]) || line[keyEnd] == '-'))
            keyEnd++;
        var at = keyEnd;
        while (at < line.Length && line[at] is ' ' or '\t')
            at++;
        var isKey = keyEnd > 0 && char.IsAsciiLetter(line[0]) && at < line.Length && line[at] == '=';
        return isKey ? line[..keyEnd] : line;
    }

    private static bool MentionsStrategy(string line)
    {
        const string word = "strategy";
        for (var at = line.IndexOf(word, StringComparison.OrdinalIgnoreCase);
            at >= 0;
            at = line.IndexOf(word, at + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = at + word.Length;
            if (end == line.Length || line[end] != '-')
                return true; // strategy-option only passes arguments to it
        }
        return false;
    }

    private static bool IsStockStrategyLine(string line)
    {
        var equals = line.IndexOf('=');
        return equals > 0 && line[..equals].Trim(GitSpace).Equals("strategy", StringComparison.OrdinalIgnoreCase)
            && StockStrategies.Contains(line[(equals + 1)..].Trim(GitSpace));
    }
}
