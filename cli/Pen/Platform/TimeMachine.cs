namespace Pen.Platform;

/// <summary>Keeps Pen's disposable dirs out of Time Machine backups on macOS.</summary>
/// <remarks>Time Machine already skips ~/Library/Caches, but not ~/.cache.</remarks>
internal static class TimeMachine
{
    /// <summary>
    /// Excludes <paramref name="path"/> from backups with tmutil addexclusion, a sticky exclusion that stays with the
    /// item and needs no root.
    /// </summary>
    /// <returns>Null once it's excluded, or why it couldn't be.</returns>
    public static string? TryExclude(string path)
    {
        try
        {
            var result = Proc.Capture("tmutil", ["addexclusion", path]);
            if (result.ExitStatus.ExitCode == 0)
                return null;
            var error = result.StandardError.Trim();
            return error.Length > 0 ? error : $"tmutil exited with {result.ExitStatus.ExitCode}";
        }
        catch (PenException exception)
        {
            return exception.Message;
        }
    }
}
