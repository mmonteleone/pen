using System.Diagnostics.CodeAnalysis;
using Microsoft.Win32.SafeHandles;

namespace Pen.Platform;

/// <summary>An flock(2) lock on a file, held until it's disposed.</summary>
/// <remarks>
/// The kernel drops it when the process dies, so there are no stale locks. Never waits: <see cref="TryTake"/> returns
/// null when someone else holds a conflicting lock.
/// </remarks>
internal sealed class FileLock : IDisposable
{
    private FileLock(string path, SafeFileHandle handle)
    {
        Path = path;
        Handle = handle;
    }

    public string Path { get; }

    /// <summary>Gets the lock's file descriptor, for checking it isn't inherited.</summary>
    internal SafeFileHandle Handle { get; }

    /// <summary>Takes a lock on <paramref name="path"/>, creating the file if needed, without waiting.</summary>
    /// <returns>The lock, or null if someone else holds a conflicting one.</returns>
    public static FileLock? TryTake(string path, bool exclusive) =>
        TryLock(path, Native.OpenLockFile(path), exclusive);

    /// <summary>Takes a lock on the file at <paramref name="path"/> if it's there, without waiting.</summary>
    /// <param name="path">The lock file, which this never creates.</param>
    /// <param name="exclusive">Whether to take it exclusive.</param>
    /// <param name="missing">Set when nothing is at <paramref name="path"/>.</param>
    /// <returns>The lock, or null if the file isn't there or someone else holds a conflicting lock.</returns>
    /// <remarks>
    /// For a file whose presence means something: a probe that created one that was deleted would bring it back.
    /// </remarks>
    [SuppressMessage("Reliability", "CA2000", Justification = "TryLock owns the handle: it keeps or closes it")]
    public static FileLock? TryTakeExisting(string path, bool exclusive, out bool missing)
    {
        var handle = Native.OpenExistingLockFile(path);
        missing = handle is null;
        if (handle is null)
            return null;
        return TryLock(path, handle, exclusive);
    }

    /// <summary>How long <see cref="TryTakeExistingPastProbes"/> keeps trying.</summary>
    internal static readonly TimeSpan ProbeWait = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan ProbePoll = TimeSpan.FromMilliseconds(5);

    /// <summary>
    /// Takes a lock on the file at <paramref name="path"/> if it's there, like <see cref="TryTakeExisting"/>, but
    /// keeps trying for <see cref="ProbeWait"/> while the take fails.
    /// </summary>
    /// <param name="path">The lock file, which this never creates.</param>
    /// <param name="exclusive">Whether to take it exclusive.</param>
    /// <param name="clock">The clock the wait is measured on.</param>
    /// <param name="missing">Set when nothing is at <paramref name="path"/>, which ends the wait.</param>
    /// <returns>The lock, or null if the file isn't there or a conflicting lock outlasted the wait.</returns>
    /// <remarks>
    /// For a take that mustn't fail just because another process's <see cref="IsHeld"/> probe holds the lock exclusive
    /// for a moment.
    /// </remarks>
    public static FileLock? TryTakeExistingPastProbes(string path, bool exclusive, TimeProvider clock, out bool missing)
    {
        var started = clock.GetTimestamp();
        while (true)
        {
            var held = TryTakeExisting(path, exclusive, out missing);
            if (held is not null || missing || clock.GetElapsedTime(started) > ProbeWait)
                return held;
            Retry.Wait(ProbePoll);
        }
    }

    /// <summary>Checks whether someone holds a lock on the file at <paramref name="path"/>, if it's there.</summary>
    /// <returns>True if the file is there and an exclusive take fails; false if it's free or not there.</returns>
    /// <remarks>
    /// The probe holds the lock exclusive for a moment, so a take that doesn't wait can fail meanwhile
    /// (<see cref="TryTakeExistingPastProbes"/> waits that out).
    /// </remarks>
    public static bool IsHeld(string path)
    {
        using var probe = TryTakeExisting(path, exclusive: true, out var missing);
        return probe is null && !missing;
    }

    /// <summary>Locks <paramref name="handle"/>, which the result owns; on failure it's closed.</summary>
    private static FileLock? TryLock(string path, SafeFileHandle handle, bool exclusive)
    {
        try
        {
            if (Native.Flock(handle, (exclusive ? Native.LOCK_EX : Native.LOCK_SH) | Native.LOCK_NB))
                return new FileLock(path, handle);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        handle.Dispose();
        return null;
    }

    /// <summary>Releases the lock.</summary>
    public void Dispose() => Handle.Dispose(); // closing the fd releases the lock
}
