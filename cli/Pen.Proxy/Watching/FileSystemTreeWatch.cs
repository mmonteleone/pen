using System.Globalization;
using System.Security.Cryptography;

namespace Pen.Proxy.Watching;

/// <summary>A watch of a tree through <see cref="FileSystemWatcher"/>, with a canary beside it: a directory of its own,
/// outside the tree and out of the agent's reach, watched the same way, where each ping makes a file whose
/// notification comes back as the echo.</summary>
/// <remarks>On macOS, which only tests run on, each watcher has a stream of its own, so the canary is a guess.
/// </remarks>
internal sealed class FileSystemTreeWatch : ITreeWatch
{
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private readonly Lock _gate = new();
    private readonly string _canaryDirectory;
    private FileSystemWatcher? _tree;
    private FileSystemWatcher? _canary;
    private long _lastPing;
    private bool _disposed;

    private FileSystemTreeWatch(string canaryDirectory) => _canaryDirectory = canaryDirectory;

    /// <summary>Starts watching <paramref name="tree"/>, and the canary's own directory, which it makes under
    /// <paramref name="canaryParent"/>.</summary>
    /// <param name="tree">The tree's root.</param>
    /// <param name="canaryParent">Where to make the canary's directory, outside the tree; made if it isn't there.
    /// </param>
    /// <param name="notices">Where to report.</param>
    /// <returns>The watch.</returns>
    /// <exception cref="IOException">Either couldn't be watched, or the canary's directory couldn't be made.
    /// </exception>
    /// <exception cref="UnauthorizedAccessException">The canary's directory couldn't be made.</exception>
    /// <exception cref="ArgumentException">The tree isn't there.</exception>
    public static FileSystemTreeWatch Start(string tree, string canaryParent, TreeNotices notices)
    {
        Span<byte> suffix = stackalloc byte[8];
        RandomNumberGenerator.Fill(suffix);
        var canaryDirectory = Path.Combine(canaryParent, "watcher-canary-" + Convert.ToHexStringLower(suffix));
        Directory.CreateDirectory(canaryDirectory, OwnerOnly);
        var watch = new FileSystemTreeWatch(canaryDirectory);
        try
        {
            watch._canary = new FileSystemWatcher(canaryDirectory)
            {
                NotifyFilter = NotifyFilters.FileName,
            };
            watch._canary.Created += (_, change) =>
            {
                if (TryParse(change.Name, out var sequence))
                    notices.Echoed(sequence);
            };
            watch._canary.Error += (_, failure) => notices.Failed(failure.GetException());
            watch._canary.EnableRaisingEvents = true;

            watch._tree = new FileSystemWatcher(tree)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                InternalBufferSize = 64 * 1024,
            };
            watch._tree.Created += (_, change) => notices.Appeared(change.FullPath);
            watch._tree.Renamed += (_, change) => notices.Appeared(change.FullPath);
            watch._tree.Changed += (_, change) => notices.Changed(change.FullPath);
            watch._tree.Error += (_, failure) => notices.Failed(failure.GetException());
            watch._tree.EnableRaisingEvents = true;
            return watch;
        }
        catch
        {
            watch.Dispose();
            throw;
        }
    }

    public void Ping(long sequence)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            File.Create(Path.Combine(_canaryDirectory, Name(sequence)), 1, FileOptions.None).Dispose();
            if (_lastPing > 0)
                File.Delete(Path.Combine(_canaryDirectory, Name(_lastPing)));
            _lastPing = sequence;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        _tree?.Dispose();
        _canary?.Dispose();
        try
        {
            Directory.Delete(_canaryDirectory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Left behind: a directory of its own, with a file at most.
        }
    }

    private static string Name(long sequence) => sequence.ToString(CultureInfo.InvariantCulture);

    /// <summary>Reads a canary's number from its file's name.</summary>
    private static bool TryParse(string? name, out long sequence) =>
        long.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out sequence);
}
