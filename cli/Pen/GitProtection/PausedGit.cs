using System.Text;
using Pen.Platform;
using Pen.Shared.Git;

namespace Pen.GitProtection;

/// <summary>
/// Finds rebase, am, cherry-pick and revert state left in a git dir, which the sandbox can write, and words the
/// warning about it.
/// </summary>
/// <remarks>
/// Continuing a paused operation runs commands on this machine, but it may be the user's own, so it's reported and
/// left in place, apart from what <see cref="PromptHazardScan"/> finds. This reads files directly and never runs git.
/// Every file is hostile input: anything Pen can't read is reported as such, so a planted file can't hang this or
/// silence it. What git does with each file was checked against git 2.56.
/// </remarks>
internal static class PausedGit
{
    /// <summary>The most lines listed from one file.</summary>
    internal const int MaxLines = RepoGuard.MaxListed;

    /// <summary>The most characters shown of one line.</summary>
    /// <remarks>So a line can't flood the terminal or push its end out of sight unnoticed.</remarks>
    internal const int MaxLineLength = 200;

    /// <summary>
    /// Finds the paused operations in <paramref name="gitDir"/>, its worktree entries, and its module repos and their
    /// worktree entries.
    /// </summary>
    /// <returns>
    /// What it found, in order; if it couldn't finish, last an entry for the git dir that says so. Never throws.
    /// </returns>
    public static IReadOnlyList<PausedOp> Find(string gitDir) => new PausedOpSearch(gitDir).Run();

    private static string FormatNotRunHeading(string file) =>
        $"exec lines in {file} (git doesn't run them from this file):";

    /// <summary>Reads the exec lines in a todo file into a note.</summary>
    /// <returns>The note, or null if the file isn't there or has none.</returns>
    /// <remarks>
    /// Git runs exec lines only from rebase-merge/git-rebase-todo. The todo's other copies and sequencer/todo (where
    /// git refuses anything but pick or revert) run nothing, but they're listed too, so nothing here depends on which
    /// version of git reads them.
    /// </remarks>
    private static PausedNote? ReadExecNote(string dir, string file, string heading)
    {
        var read = ReadText(Path.Combine(dir, file));
        if (read is FileText.Unreadable { Problem: var problem })
            return new($"couldn't read {file}, so pen can't say what it would run: {problem}", []);
        return read is FileText.Read { Text: var text } ? CreateLinesNote(heading, ContentRules.ExecLines(text)) : null;
    }

    /// <summary>Reads rebase-merge/strategy into a note if it names a strategy other than git's own.</summary>
    /// <remarks>
    /// Git runs any merge strategy other than the stock ones as a program named git-merge-&lt;strategy&gt;, and
    /// "x/../evil" reaches a planted file through a directory named git-merge-x.
    /// </remarks>
    private static PausedNote? ReadStrategyFileNote(string dir)
    {
        var read = ReadText(Path.Combine(dir, "strategy"));
        if (read is FileText.Unreadable { Problem: var problem })
            return new($"couldn't read strategy, which can name a program for git to run: {problem}", []);
        var value = read is FileText.Read { Text: var text } ? text.TrimEnd('\n', '\r') : null;
        if (string.IsNullOrEmpty(value) || ContentRules.IsStockStrategy(value))
            return null;
        return CreateLinesNote(FormatStrategyHeading("strategy"), [value]);
    }

    /// <summary>Reads the lines of sequencer/opts that could set a strategy other than git's own into a note.</summary>
    private static PausedNote? ReadOptsNote(string dir)
    {
        var read = ReadText(Path.Combine(dir, "opts"));
        if (read is FileText.Unreadable { Problem: var problem })
            return new($"couldn't read opts, which can name a program for git to run: {problem}", []);
        return read is FileText.Read { Text: var text }
            ? CreateLinesNote(FormatStrategyHeading("opts"), ContentRules.StrategyLines(text))
            : null;
    }

    private static string FormatStrategyHeading(string file) => $"a merge strategy in {file} that isn't " +
        "one of git's own: git runs it as a program on this machine when the operation continues:";

    /// <summary>Reads rebase-apply/apply-opt into a note if it holds options.</summary>
    /// <remarks>
    /// rebase-apply runs nothing itself, but apply-opt passes options to git apply, and --build-fake-ancestor writes
    /// a file anywhere.
    /// </remarks>
    private static PausedNote? ReadApplyOptNote(string dir)
    {
        var read = ReadText(Path.Combine(dir, "apply-opt"));
        if (read is FileText.Unreadable { Problem: var problem })
            return new($"couldn't read apply-opt, which holds options for git apply: {problem}", []);
        var value = read is FileText.Read { Text: var text } ? text.Trim() : null;
        if (string.IsNullOrEmpty(value))
            return null;
        return CreateLinesNote("options for git apply in apply-opt, one of " +
            "which can overwrite any file (--build-fake-ancestor):", [value]);
    }

    /// <summary>Creates a note listing the first lines, each made safe to print.</summary>
    /// <returns>The note, or null if there are no lines.</returns>
    private static PausedNote? CreateLinesNote(string heading, IReadOnlyList<string> lines) =>
        lines.Count == 0 ? null
            : new(heading, lines.Take(MaxLines).Select(FormatLine).ToList(), Math.Max(0, lines.Count - MaxLines));

    /// <summary>Formats a line of hostile text as one printable line of bounded length.</summary>
    internal static string FormatLine(string line) =>
        line.Length <= MaxLineLength ? Out.Field(line)
            : $"{Out.Field(line[..MaxLineLength])} … ({line.Length - MaxLineLength} more characters)";

    /// <summary>Reads a file's text.</summary>
    /// <returns>
    /// The text; <see cref="FileText.Missing"/> if it isn't there; or why it can't be read.
    /// </returns>
    /// <remarks>
    /// As bytes, since a byte-order mark must not change how the lines are seen, and git splits and parses bytes too.
    /// </remarks>
    private static FileText ReadText(string path)
    {
        try
        {
            if (PathChecks.IsLink(path))
                return new FileText.Unreadable("it's a symlink");
            var bytes = Native.ReadProtected(path)?.Bytes;
            return bytes is null
                ? new FileText.Unreadable("it isn't a regular file of a reasonable size")
                : new FileText.Read(Encoding.UTF8.GetString(bytes));
        }
        catch (FileNotFoundException)
        {
            return new FileText.Missing();
        }
        catch (DirectoryNotFoundException)
        {
            return new FileText.Missing();
        }
        catch (Exception exception)
        {
            return new FileText.Unreadable(
                exception is UnauthorizedAccessException ? "permission denied" : Out.Describe(exception));
        }
    }

    /// <summary>
    /// What <see cref="ReadText"/> found: the file's text, that it isn't there, or why it can't be read, which are
    /// all there are.
    /// </summary>
    private abstract record FileText
    {
        private FileText()
        {
        }

        /// <summary>The file isn't there.</summary>
        public sealed record Missing : FileText;

        /// <summary>The file's bytes, decoded as UTF-8.</summary>
        public sealed record Read(string Text) : FileText;

        /// <summary>The file is there but can't be read as a regular file, and why.</summary>
        public sealed record Unreadable(string Problem) : FileText;
    }

    /// <summary>
    /// Words the warning for what <see cref="Find"/> returned, with paths relative to the project dir where they can
    /// be.
    /// </summary>
    public static MessageParts Warning(string dir, IReadOnlyList<PausedOp> paused)
    {
        List<string> details = [];
        foreach (var operation in paused.Take(RepoGuard.MaxListed))
            AddOperation(details, dir, operation);
        var rest = paused.Skip(RepoGuard.MaxListed).ToList();
        if (rest.Count > 0)
        {
            var line = $"… and {rest.Count} more";
            var withNotes = rest.Count(operation => operation.Notes.Count > 0);
            if (withNotes > 0)
                line += $", {withNotes} of them with something to look at";
            details.Add(line);
        }
        details.Add("A short entry isn't a clean bill: pen parses only the todo files, the merge strategy and " +
            "git apply's options, and can't vouch for what a pick brings in or the text reword opens in your editor.");
        return new("git has paused operations here. They may be yours, but the " +
                "sandbox could write to them, and continuing one runs what it says on this machine:",
            details,
            "Inspect each one before git rebase --continue or --skip (or the same for git am, cherry-pick or revert).");
    }

    /// <summary>Adds one paused operation and its notes to the warning's details, each note nested under it.</summary>
    private static void AddOperation(List<string> details, string dir, PausedOp operation)
    {
        details.Add($"{PathChecks.FormatPath(dir, operation.Path)}: {operation.Kind}");
        foreach (var note in operation.Notes)
        {
            details.Add("  " + note.Text);
            details.AddRange(note.Lines.Select(line => "    " + line));
            if (note.More > 0)
                details.Add($"    … and {note.More} more");
        }
    }

    /// <summary>One search of a git dir for paused operations, which keeps what it finds as it goes.</summary>
    private sealed class PausedOpSearch(string gitDir)
    {
        private readonly List<PausedOp> _found = [];

        /// <summary>Searches the git dir, its worktree entries, its module repos and theirs. Call it once.</summary>
        /// <returns>What it found; if it stopped, what it found before, then an entry that says so.</returns>
        public IReadOnlyList<PausedOp> Run()
        {
            try
            {
                GitDirWalk.Visit(gitDir, Visit, AddUnreachable, tryMakeListable: null);
            }
            catch (Exception exception)
            {
                _found.Add(new(gitDir, "a git dir pen couldn't finish looking through",
                    [new($"it may hold more paused state: {Out.Describe(exception)}", [])]));
            }
            return [.. _found];
        }

        private void AddUnreachable(string path) =>
            _found.Add(new(path, "a worktree's git files pen couldn't look in", [new("it may hold paused state", [])]));

        /// <summary>Looks for each kind of paused operation in one git dir or worktree entry.</summary>
        private void Visit(string dir)
        {
            AddIfPresent(Path.Combine(dir, "rebase-merge"), "a paused rebase", state => [
                ReadExecNote(state, "git-rebase-todo", "exec lines in git-rebase-todo, " +
                    "which run on this machine at git rebase --continue or --skip:"),
                ReadExecNote(state, "git-rebase-todo.backup", FormatNotRunHeading("git-rebase-todo.backup")),
                ReadExecNote(state, "done", FormatNotRunHeading("done")),
                ReadStrategyFileNote(state),
            ]);
            AddIfPresent(Path.Combine(dir, "rebase-apply"), "a paused rebase or git am",
                state => [ReadApplyOptNote(state)]);
            AddIfPresent(Path.Combine(dir, "sequencer"), "a paused cherry-pick or revert", state => [
                ReadExecNote(state, "todo", FormatNotRunHeading("todo")),
                ReadOptsNote(state),
            ]);
        }

        /// <summary>Adds the state directory <paramref name="dir"/> as a paused operation, if it's there.</summary>
        /// <remarks>
        /// <paramref name="readNotes"/> gives null where there's nothing to say, and is called only if it's a real
        /// directory.
        /// </remarks>
        private void AddIfPresent(string dir, string kind, Func<string, PausedNote?[]> readNotes)
        {
            if (!PathChecks.ExistsOrIsLink(dir))
                return;
            if (PathChecks.IsLink(dir))
                _found.Add(new(dir, kind, [new("can't read the todo in it: it's a symlink", [])]));
            else if (!Directory.Exists(dir))
                _found.Add(new(dir, kind, [new("can't read the todo in it: it isn't a directory", [])]));
            else
                _found.Add(new(dir, kind, [.. readNotes(dir).OfType<PausedNote>()]));
        }
    }
}

/// <summary>
/// A detail of a paused operation: a heading, the lines under it, already safe to print, and how many more lines
/// there were than are listed.
/// </summary>
internal sealed record PausedNote(string Text, IReadOnlyList<string> Lines, int More = 0);

/// <summary>
/// State for a paused operation in a git dir, as found: its state directory, what kind of operation it is in words,
/// and what in it is worth a look.
/// </summary>
internal sealed record PausedOp(string Path, string Kind, IReadOnlyList<PausedNote> Notes);
