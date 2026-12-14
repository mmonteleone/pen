namespace Pen.Sessions;

/// <summary>How ending a session went.</summary>
/// <param name="CheckFinished">Whether its .git check finished.</param>
/// <param name="ReminderDir">
/// The dir to give a signing reminder for, or null if the check failed, moved something or put a file back.
/// </param>
internal readonly record struct SessionEndResult(bool CheckFinished, string? ReminderDir)
{
    /// <summary>
    /// Gets whether the session's end check couldn't finish where it should be run again (the check of the working
    /// tree, or a docker session's full check, <see cref="SessionDir.EndCheckPendingMarker"/>), so the session stays
    /// open for the next pen command to check again, and no session starts in the project until then.
    /// </summary>
    public bool EndCheckPending { get; init; }
}
