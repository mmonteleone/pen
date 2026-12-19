using System.Text;
using Pen.Platform;

namespace Pen.CommandLine;

/// <summary>What the word at the cursor could be, as <see cref="CommandCompleter"/> found it.</summary>
/// <param name="Candidates">What it could be, in the order to offer them.</param>
/// <param name="OffersFiles">Whether the shell should offer file names when no candidate is left.</param>
internal sealed record Completion(IReadOnlyList<CompletionCandidate> Candidates, bool OffersFiles)
{
    /// <summary>Nothing to offer, not even file names.</summary>
    public static readonly Completion Nothing = new([], OffersFiles: false);

    /// <summary>File names only, which the shell completes by itself.</summary>
    public static readonly Completion Files = new([], OffersFiles: true);

    /// <summary>
    /// Formats the answer for the completion scripts: files or none, then a line for each candidate that can be
    /// offered, the whole word and, after a tab, its description.
    /// </summary>
    /// <remarks>
    /// Bash inserts a candidate on the command line unquoted, and some come from files an agent can write, so every one
    /// goes through <see cref="IsSafe"/> here, as it's written, whatever source it came from. One that fails is dropped
    /// rather than quoted, which each shell does its own way. Descriptions are only shown, so they're escaped.
    /// </remarks>
    public string Format()
    {
        var text = new StringBuilder(OffersFiles ? "files\n" : "none\n");
        foreach (var candidate in Candidates.Where(IsSafe))
        {
            text.Append(candidate.Word);
            if (candidate.Description.Length > 0)
                text.Append('\t').Append(Out.Field(candidate.Description));
            text.Append('\n');
        }
        return text.ToString();
    }

    /// <summary>
    /// Checks whether a shell takes <paramref name="candidate"/> as the plain word it is, with nothing to quote: it's
    /// not empty, holds only letters, digits and _ . / @ % + , : = -, and its value doesn't start with -, which a
    /// command would read as an option.
    /// </summary>
    internal static bool IsSafe(CompletionCandidate candidate) =>
        candidate.Word.Length > 0
            && !candidate.Value.StartsWith('-')
            && candidate.Word.EnumerateRunes().All(rune =>
                Rune.IsLetterOrDigit(rune) || (rune.IsAscii && "_./@%+,:=-".Contains((char)rune.Value)));
}

/// <summary>One thing the word at the cursor could be.</summary>
/// <param name="Value">The value: a name, a session's ID or a path; empty when the word is an option alone.</param>
/// <param name="Description">What it is, for the shells that show it, as read: it may be an agent's words.</param>
internal sealed record CompletionCandidate(string Value, string Description)
{
    /// <summary>
    /// Gets the option that comes before <see cref="Value"/> in the word: --docker, --tool= or empty.
    /// </summary>
    public string Option { get; init; } = "";

    /// <summary>Gets the whole word.</summary>
    public string Word => Option + Value;
}
