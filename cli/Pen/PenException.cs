namespace Pen;

/// <summary>
/// A refusal or error shown to the user as "pen: error: message", with any details and hint below it.
/// </summary>
/// <param name="message">The message's headline, without a label.</param>
/// <param name="exitCode">The exit code Pen ends with.</param>
/// <param name="details">Lines shown under the headline, indented.</param>
/// <param name="hint">What to do next, shown last after "hint: ".</param>
internal sealed class PenException(
    string message, int exitCode = 1, IReadOnlyList<string>? details = null, string? hint = null) : Exception(message)
{
    /// <summary>Gets the exit code Pen ends with.</summary>
    public int ExitCode { get; } = exitCode;

    /// <summary>Gets the lines shown under the headline, if any.</summary>
    public IReadOnlyList<string>? Details { get; } = details;

    /// <summary>Gets what to do next, if there's a hint.</summary>
    public string? Hint { get; } = hint;

    /// <summary>Makes the same error with another headline, keeping its exit code, details and hint.</summary>
    public PenException WithHeadline(string headline) => new(headline, ExitCode, Details, Hint);
}
