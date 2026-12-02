using System.Security.Cryptography;
using Pen.Platform;

namespace Pen.Sessions;

/// <summary>
/// One pen attach's file in its session's attach dir, attach/&lt;pid&gt;-&lt;random&gt;.lock, held exclusive while
/// the attach runs, so other Pens can count the session's attached shells.
/// </summary>
/// <remarks>
/// <para>
/// The file is made under a temporary name, locked, then renamed into place, and deleted before its lock is released,
/// so a .lock file there is unlocked only once its holder has died. Probes (<see cref="CountHeld"/>) open files that
/// are there, never creating one, and take them shared, so they don't bring back a file that was deleted or get in
/// each other's way.
/// </para>
/// <para>
/// A holder that dies between making the temporary file and renaming it leaves that file, which probes ignore, until
/// the session's files are deleted.
/// </para>
/// </remarks>
internal sealed class AttachFile : IDisposable
{
    private const string LockSuffix = ".lock";
    private const string TemporarySuffix = ".tmp";

    private readonly FileLock _lock;

    private AttachFile(FileLock held, string path)
    {
        _lock = held;
        Path = path;
    }

    /// <summary>Gets the path of the file in the attach dir.</summary>
    public string Path { get; }

    /// <summary>
    /// Gets the attach's ID, the file's name without .lock: &lt;pid&gt;-&lt;random hex&gt;, so only a-z, 0-9 and -,
    /// which the entrypoint's --attach and --signal take.
    /// </summary>
    public string Id => System.IO.Path.GetFileName(Path)[..^LockSuffix.Length];

    /// <summary>
    /// Makes and locks a new attach file for this process in <paramref name="session"/>'s attach dir.
    /// </summary>
    /// <returns>The file, held exclusive until it's disposed.</returns>
    /// <exception cref="IOException">The attach dir isn't there, or the file can't be made.</exception>
    public static AttachFile Create(SessionDir session)
    {
        var name = $"{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8))}";
        var temporary = System.IO.Path.Combine(session.AttachDir, name + TemporarySuffix);
        var path = System.IO.Path.Combine(session.AttachDir, name + LockSuffix);
        // Nothing else takes a new file's lock: its name is this process's own.
        var held = FileLock.TryTake(temporary, exclusive: true)
            ?? throw new InvalidOperationException("new attach file's lock is taken");
        try
        {
            File.Move(temporary, path);
            return new AttachFile(held, path);
        }
        catch
        {
            TryDelete(temporary);
            held.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Counts the attach files held in <paramref name="session"/>'s attach dir, deleting those whose holder died.
    /// </summary>
    /// <returns>How many are held: one per pen attach running; none when there's no attach dir.</returns>
    public static int CountHeld(SessionDir session)
    {
        List<string> paths;
        try
        {
            paths = [.. Directory.EnumerateFiles(session.AttachDir)
                .Where(path => path.EndsWith(LockSuffix, StringComparison.Ordinal))];
        }
        catch (DirectoryNotFoundException)
        {
            return 0;
        }
        return paths.Count(IsHeldOrDelete);
    }

    /// <summary>Checks whether the attach file at <paramref name="path"/> is held, deleting it if it isn't.</summary>
    /// <returns>True if it's held, or can't be probed; false if it's gone or was stale.</returns>
    private static bool IsHeldOrDelete(string path)
    {
        try
        {
            // A file deleted since the listing is one whose attach exited.
            using var probe = FileLock.TryTakeExisting(path, exclusive: false, out var missing);
            if (probe is null)
                return !missing;
            TryDelete(path);
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>Deletes the file, then releases its lock.</summary>
    public void Dispose()
    {
        TryDelete(Path);
        _lock.Dispose();
    }

    /// <summary>Deletes <paramref name="path"/>, leaving it for a later probe if that fails.</summary>
    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
