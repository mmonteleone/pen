namespace Pen.Platform;

/// <summary>A message for <see cref="Out"/> to write at a level: a headline, details and a hint.</summary>
/// <param name="Headline">The first line, without a label.</param>
/// <param name="Details">Lines shown under the headline, indented; a nested one starts with 2 more spaces.</param>
/// <param name="Hint">What to do next, shown last after "hint: ", or null.</param>
internal sealed record MessageParts(string Headline, IReadOnlyList<string> Details, string? Hint = null)
{
    /// <summary>Formats the message at <paramref name="level"/>: <see cref="OutputStyle.FormatMessage"/>.</summary>
    public string Format(MessageLevel level, bool color = false) =>
        OutputStyle.FormatMessage(level, Headline, Details, Hint, color);
}
