using System.Runtime.InteropServices;

namespace Pen.Sessions;

/// <summary>What pen attach makes of its docker exec's exit, given the signals it got while that ran.</summary>
/// <param name="ExitCode">pen attach's exit code: the docker exec's, or 128 plus the signal's number.</param>
/// <param name="Interruption">
/// The signal the docker exec's exit was its own reaction to, so the command may still be running; null when the exit
/// code is the command's.
/// </param>
internal sealed record AttachOutcome(int ExitCode, PosixSignal? Interruption)
{
    /// <summary>The docker exec client's exit code after a SIGQUIT, once it has dumped its goroutines.</summary>
    private const int QuitDump = 2;

    /// <summary>Decides what a docker exec's exit says.</summary>
    /// <param name="signals">
    /// Each signal pen attach got while the docker exec ran, which it passed on or tried to, first come first; none if
    /// none came.
    /// </param>
    /// <param name="killed">
    /// Whether pen attach stopped the docker exec itself, with SIGTERM or SIGKILL after its grace, and a signal ended
    /// it.
    /// </param>
    /// <param name="exitCode">The docker exec's exit code.</param>
    /// <returns>
    /// The exit code passed through when no signal came, or when the exit code is none the docker exec gives on its
    /// own for any of <paramref name="signals"/>, so the command chose it; otherwise the interruption by the first of
    /// them, with 128 plus its number.
    /// </returns>
    /// <remarks>
    /// The docker exec client handles signals itself, leaving the command running in the container: on SIGINT or
    /// SIGTERM it detaches and exits 0, on SIGQUIT it dumps its goroutines and exits 2, and SIGHUP, or a signal that
    /// comes before its handlers are set, ends it with 128 plus the signal's number. pen attach's own stop gives 143
    /// or 137.
    /// </remarks>
    public static AttachOutcome Decide(IReadOnlyList<PosixSignal> signals, bool killed, int exitCode)
    {
        if (signals.Count == 0)
            return new(exitCode, null);
        var first = signals[0];
        var ownReaction = exitCode == 0
            || (exitCode == QuitDump && signals.Contains(PosixSignal.SIGQUIT))
            || signals.Any(signal => exitCode == AttachSignals.ExitCodeFor(signal))
            || (killed && exitCode is 137 or 143);
        return ownReaction ? new(AttachSignals.ExitCodeFor(first), first) : new(exitCode, null);
    }
}
