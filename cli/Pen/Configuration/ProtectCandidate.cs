using Pen.Masking;
using Pen.Platform;

namespace Pen.Configuration;

/// <summary>A path pen init suggests protecting, and why it matters.</summary>
/// <param name="Entry">The protect entry as written to config: a trailing / marks a directory.</param>
/// <param name="Reason">One line of why a tool on the host acting on the path is a risk; safe for a comment.</param>
internal sealed record ProtectCandidate(string Entry, string Reason)
{
    public const string ResourceName = "templates/project/protect.txt";

    /// <summary>The path without the entry's trailing /, relative to the project dir.</summary>
    public string Path => Entry.TrimEnd('/');

    /// <summary>Whether the entry names a directory.</summary>
    public bool IsDirectory => Entry.EndsWith('/');

    /// <summary>Reads the candidates from the embedded file, in its order.</summary>
    /// <exception cref="InvalidOperationException">A line isn't an entry protect accepts and a reason.</exception>
    public static IReadOnlyList<ProtectCandidate> Load() => Parse(Embedded.ReadText(ResourceName));

    /// <summary>
    /// Parses <paramref name="text"/>: a path then its reason on each line, which blank lines and lines starting with #
    /// leave out.
    /// </summary>
    /// <exception cref="InvalidOperationException">A line isn't an entry protect accepts and a reason.</exception>
    internal static IReadOnlyList<ProtectCandidate> Parse(string text)
    {
        List<ProtectCandidate> candidates = [];
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var split = line.IndexOfAny([' ', '\t']);
            var entry = split < 0 ? line : line[..split];
            var reason = split < 0 ? "" : line[split..].Trim();
            if (reason.Length == 0 || !ProjectDetection.IsSafeName(reason))
                throw new InvalidOperationException($"{ResourceName}: {entry} needs a one-line reason");
            if (!ProtectEntry.TryParse(entry, out _, out var problem))
                throw new InvalidOperationException($"{ResourceName}: {entry}: {problem}");
            candidates.Add(new ProtectCandidate(entry, reason));
        }
        return candidates;
    }
}
