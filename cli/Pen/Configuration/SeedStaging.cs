using System.Diagnostics.CodeAnalysis;
using Pen.Platform;
using Pen.Projects;
using Pen.Shared.Text;

namespace Pen.Configuration;

/// <summary>
/// Copies the home seed into a session's dir, following its symlinks but never into a directory a sandbox writes.
/// </summary>
/// <remarks>
/// <para>
/// A symlink a sandbox makes resolves on the host. Without the link rule, a planted <c>x.md -&gt; ~/.ssh/id_ed25519</c>
/// in another repo's shared skills dir, or a directory there swapped for a link to ~/.ssh, would copy the key into
/// every sandbox. So a link is refused when its target, or any directory or symlink on the way to it, is inside one of
/// the <see cref="SandboxTrees"/>, or inside ~/.config/pen outside the seed (config.toml holds secrets). That holds for
/// every link, inside linked directories too, and a real directory that is one of the trees is refused as well.
/// </para>
/// <para>
/// A link is resolved one component at a time with lstat and readlink, never realpath alone, so each directory and
/// symlink on the way is seen and checked. Everything is matched by device and inode, so a different spelling of a
/// path (case, a firmlink, another link) can't slip past. A directory is listed by name alone with readdir, so no
/// entry is stat'ed, through a symlink or otherwise, before Pen's checks: .NET's listing stats each symlink's target,
/// and a link whose way a sandbox can lead to a stalled mount would stall every start. Each entry's type is then
/// checked with lstat, and anything but a directory or regular file is skipped before it's opened. Files are opened
/// with O_NOFOLLOW and O_NONBLOCK and copied only if fstat shows the regular file that was checked, so neither a FIFO
/// nor a file swapped after its check can stall or redirect a file's copy. Directories are listed by path once
/// checked: one a host process swaps for a symlink in between is followed, which a sandbox can't do, as it writes
/// none of the directories staged.
/// </para>
/// <para>
/// The seed itself (~/.config/pen/home) may be a symlink, which is followed by the same rules, except that its target
/// mustn't be inside ~/.config/pen at all. Staging writes only below the destination, makes what it copies readable
/// (directories 755, files 644, or 755 when the user execute bit is set), and stops past
/// <see cref="SeedLimits.MaxBytes"/> or <see cref="SeedLimits.MaxEntries"/>. A problem with the seed only warns and
/// skips: staging stops the session only if the destination can't be created (a full disk, say).
/// </para>
/// <para>
/// Of .claude/projects, only the dirs Claude Code keeps for this project are staged: the project dir's and, when it
/// differs, the main checkout's, where Claude Code keeps the auto memory a repo's worktrees share. No entry named
/// .git, in any case and of any type, is staged at any depth (<see cref="IsGitEntry"/>).
/// </para>
/// </remarks>
/// <param name="host">The host.</param>
/// <param name="trees">The directories a sandbox writes.</param>
/// <param name="limits">How much is staged at most.</param>
/// <param name="projectDir">The project dir, the session's working directory.</param>
/// <param name="repoDir">The main checkout, which is <paramref name="projectDir"/> outside a linked worktree.</param>
internal sealed class SeedStaging(
    HostEnv host,
    SandboxTrees trees,
    SeedLimits limits,
    string projectDir,
    string repoDir)
{
    /// <summary>The most symlinks one resolution follows, as Linux's own limit (40) for a path.</summary>
    private const int MaxLinkHops = 40;

    /// <summary>The deepest directory staged, so a deep tree can't run Pen out of stack.</summary>
    private const int MaxDepth = 128;

    /// <summary>How many warnings the result lists, then a count of the rest.</summary>
    private const int MaxWarnings = 20;

    private const UnixFileMode Readable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead
        | UnixFileMode.OtherRead;

    private const UnixFileMode Executable = Readable | UnixFileMode.UserExecute | UnixFileMode.GroupExecute
        | UnixFileMode.OtherExecute;

    /// <summary>
    /// The seed-relative paths sync-seed.sh never copies into a home: logins and Docker state belong to the sandbox.
    /// </summary>
    /// <remarks>.claude.json is staged: sync-seed.sh merges its mcpServers map.</remarks>
    private static readonly HashSet<string> Skipped = new(StringComparer.Ordinal)
    {
        ".claude/.credentials.json",
        ".codex/auth.json",
        ".local/share/opencode/auth.json",
        ".pi/agent/auth.json",
        ".docker",
    };

    private readonly List<string> _warnings = [];
    private readonly HashSet<(ulong Device, ulong Inode)> _ancestors = [];
    private readonly string[] _projectsPrefixes =
    [
        .. new[] { projectDir, repoDir }.Distinct(StringComparer.Ordinal)
            .Select(dir => ".claude/projects/" + ComputeClaudeSlug(dir)),
    ];
    private FileStatus? _configDir;
    private FileStatus? _seed;
    private int _warningCount;
    private string? _firstGitEntry;
    private int _gitEntries;
    private int _entries;
    private int _files;
    private long _bytes;
    private bool _stopped;

    /// <summary>
    /// Stages the seed into <paramref name="destination"/>, which it creates and which must not exist yet. Call it
    /// once per instance.
    /// </summary>
    /// <remarks>Problems with the seed are warnings; only creating the destination throws.</remarks>
    /// <returns>What was staged, and the warnings to show.</returns>
    /// <exception cref="IOException">The destination can't be created.</exception>
    /// <exception cref="UnauthorizedAccessException">The destination can't be created.</exception>
    public SeedStagingResult Stage(string destination)
    {
        CreateDirectory(destination);
        try
        {
            StageSeed(destination);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Warn($"couldn't stage all of the home seed: {Out.Describe(exception)}");
        }

        // The .git line comes first and isn't capped, so the count of capped warnings that follows them is about them.
        List<string> warnings = [];
        if (_firstGitEntry is not null)
        {
            var more = _gitEntries > 1 ? $" and {_gitEntries - 1} more .git entries" : "";
            warnings.Add($"skipping {Out.Field(_firstGitEntry)}{more} from the home seed: a repo's .git never " +
                "reaches a sandbox home");
        }
        warnings.AddRange(_warnings);
        if (_warningCount > _warnings.Count)
            warnings.Add($"… and {_warningCount - _warnings.Count} more about the home seed");
        return new(warnings, _files, _bytes);
    }

    /// <summary>
    /// Computes the name Claude Code gives a project's dir under ~/.claude/projects: <paramref name="dir"/> in Unicode
    /// normalization form C, with each UTF-16 code unit outside [A-Za-z0-9] as "-", and a name over 200 cut to 200,
    /// then "-" and a hash of the form C path in base 36.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The hash is Java's string hash in 32 bits over the UTF-16 code units, its absolute value taken without
    /// overflow, as Claude Code computes it in JavaScript.
    /// </para>
    /// <para>
    /// Claude Code normalizes its working directory to form C. A real path on macOS may be in form D (Finder and
    /// unzip make such names), so there CoreFoundation normalizes it; should that fail, the path is used as it is.
    /// On Linux the path is used as it is: Pen can't normalize there, and a Linux file system keeps a name as it was
    /// made, which is form C in all but rare cases.
    /// </para>
    /// </remarks>
    internal static string ComputeClaudeSlug(string dir)
    {
        dir = NormalizeOrKeep(dir);
        var slug = string.Create(dir.Length, dir,
            (chars, text) =>
            {
                for (var index = 0; index < text.Length; index++)
                    chars[index] = char.IsAsciiLetterOrDigit(text[index]) ? text[index] : '-';
            });
        if (slug.Length <= 200)
            return slug;
        var hash = 0;
        foreach (var unit in dir)
            hash = unchecked((hash << 5) - hash + unit);
        return slug[..200] + "-" + FormatBase36(Math.Abs((long)hash));
    }

    /// <summary>Gets <paramref name="path"/> in normalization form C where Pen can, and as it is otherwise.</summary>
    private static string NormalizeOrKeep(string path)
    {
        try
        {
            return Native.NormalizeFormC(path);
        }
        catch (OutOfMemoryException)
        {
            // CoreFoundation couldn't make the string: a path already in form C still gets its own slug.
            return path;
        }
    }

    /// <summary>Formats a non-negative number in base 36 in lower case, as JavaScript's toString(36).</summary>
    private static string FormatBase36(long value)
    {
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        if (value == 0)
            return "0";
        var text = new Stack<char>();
        for (; value > 0; value /= 36)
            text.Push(digits[(int)(value % 36)]);
        return new string([.. text]);
    }

    /// <summary>Resolves the seed and copies it, if there's one.</summary>
    private void StageSeed(string destination)
    {
        var seedDir = host.SeedDir;
        if (!Native.CanStat)
        {
            if (PathChecks.ExistsOrIsLink(seedDir))
                Warn("the home seed isn't used: pen can't check its symlinks safely on this platform");
            return;
        }
        if (Native.Stat(seedDir, follow: false) is not { } entry)
            return;

        _configDir = Native.Stat(host.ConfigDir, follow: true);
        var shown = Out.Field(host.Display(seedDir));
        if (entry.IsSymlink && !trees.IsComplete)
        {
            Warn($"the home seed {shown} isn't used: it's a symlink, and pen couldn't read " +
                $"{Out.Field(host.Display(trees.Unreadable[0]))}, so it doesn't know every directory a sandbox writes");
            return;
        }
        if (!TryResolve(seedDir, checkConfig: false, out var seed, out var refusal))
        {
            Warn($"the home seed {shown} isn't used: {refusal}");
            return;
        }
        if (seed.FollowedLink && !trees.IsComplete)
        {
            Warn($"the home seed {shown} isn't used: it goes through a symlink, and pen couldn't read " +
                $"{Out.Field(host.Display(trees.Unreadable[0]))}, so it doesn't know every directory a sandbox writes");
            return;
        }
        if (!seed.Status.IsDirectory)
        {
            Warn($"the home seed {shown} isn't used: it isn't a directory");
            return;
        }
        if (entry.IsSymlink && _configDir is { } config && seed.Chain.Any(step => IsSame(step, config)))
        {
            Warn($"the home seed {shown} isn't used: it links into {Out.Field(host.Display(host.ConfigDir))}, " +
                "which holds your config");
            return;
        }

        _seed = seed.Status;
        CopyDirectory(seed.Path, seed.Status, "", destination);
    }

    /// <summary>
    /// Copies the entries of <paramref name="dir"/>, a real path with no symlink in it, into
    /// <paramref name="destination"/>, which exists.
    /// </summary>
    /// <param name="dir">The directory to copy.</param>
    /// <param name="status">What <paramref name="dir"/> is, for the loop guard.</param>
    /// <param name="relative">Its seed-relative path, empty for the seed.</param>
    /// <param name="destination">Where its entries go.</param>
    private void CopyDirectory(string dir, FileStatus status, string relative, string destination)
    {
        _ancestors.Add((status.Device, status.Inode));
        try
        {
            // Names alone, so nothing in it is stat'ed before it's checked. One more than is left, so a seed over the
            // limit is noticed.
            var requested = Math.Max(1, limits.MaxEntries - _entries + 1);
            var names = Native.ListNames(dir, requested);
            if (names is null)
            {
                Skip(relative, "it couldn't be listed");
                return;
            }
            foreach (var name in names.Order(StringComparer.Ordinal))
            {
                if (_stopped)
                    return;
                var entryRelative = relative.Length == 0 ? name : relative + "/" + name;
                if (IsGitEntry(name))
                {
                    _firstGitEntry ??= entryRelative;
                    _gitEntries++;
                    continue;
                }
                if (IsFiltered(entryRelative))
                    continue;
                if (++_entries > limits.MaxEntries)
                {
                    Stop($"it has over {limits.MaxEntries:N0} files and directories");
                    return;
                }
                if (name.Contains('\uFFFD'))
                {
                    Skip(entryRelative, "its name isn't valid UTF-8");
                    continue;
                }
                CopyEntry(Path.Combine(dir, name), entryRelative, Path.Combine(destination, name));
            }
            // The listing is capped before the filters, so a full one may have left out names that would be staged.
            if (names.Count >= requested && !_stopped)
            {
                Warn($"staged only part of {Out.Field(relative.Length == 0 ? "the home seed" : relative)}: it lists " +
                    $"more names than pen reads near the limit of {limits.MaxEntries:N0} files and directories");
            }
        }
        finally
        {
            _ancestors.Remove((status.Device, status.Inode));
        }
    }

    /// <summary>Copies one entry, following it if it's a symlink the rules allow.</summary>
    /// <param name="path">The entry, in a directory with no symlink in its path.</param>
    /// <param name="relative">Its seed-relative path.</param>
    /// <param name="destination">Where it goes, which doesn't exist yet.</param>
    private void CopyEntry(string path, string relative, string destination)
    {
        try
        {
            CopyEntryOrThrow(path, relative, destination);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Skip(relative, $"it couldn't be copied ({Out.Describe(exception)})");
        }
    }

    /// <summary>Copies one entry as <see cref="CopyEntry"/> does, throwing if a read or write fails.</summary>
    private void CopyEntryOrThrow(string path, string relative, string destination)
    {
        if (Native.Stat(path, follow: false) is not { } status)
        {
            Skip(relative, "it couldn't be read");
            return;
        }
        if (status.IsSymlink)
        {
            if (!trees.IsComplete)
            {
                Skip(relative, "it's a symlink, and pen couldn't read " +
                    $"{Out.Field(host.Display(trees.Unreadable[0]))}, so it doesn't know every directory a " +
                    "sandbox writes");
                return;
            }
            if (!TryResolve(path, checkConfig: true, out var target, out var refusal))
            {
                Skip(relative, refusal);
                return;
            }
            path = target.Path;
            status = target.Status;
        }
        else if (FindRefusal(status) is { } refusal)
        {
            Skip(relative, refusal);
            return;
        }

        if (status.IsDirectory)
        {
            if (_ancestors.Contains((status.Device, status.Inode)))
            {
                Skip(relative, "it leads back to a directory it's in");
                return;
            }
            if (_ancestors.Count >= MaxDepth)
            {
                Skip(relative, $"it's more than {MaxDepth} directories deep");
                return;
            }
            CreateDirectory(destination);
            CopyDirectory(path, status, relative, destination);
        }
        else if (status.IsRegularFile)
        {
            CopyFile(path, status, relative, destination);
        }
        else
        {
            Skip(relative, "it isn't a regular file or a directory (a FIFO, socket or device, say)");
        }
    }

    /// <summary>
    /// Copies the regular file at <paramref name="path"/>, checked as <paramref name="status"/>, to
    /// <paramref name="destination"/>.
    /// </summary>
    private void CopyFile(string path, FileStatus status, string relative, string destination)
    {
        using var source = Native.OpenRegularNoFollow(path);
        if (source is null)
        {
            Skip(relative, "it can't be opened as a regular file");
            return;
        }
        // The open went by name: only the descriptor shows it reached the file that was checked.
        if (Native.StatOpenFile(source) is not { IsRegularFile: true } opened || !IsSame(opened, status))
        {
            Skip(relative, "it changed while pen was copying the seed");
            return;
        }
        var length = RandomAccess.GetLength(source);
        if (_bytes + length > limits.MaxBytes)
        {
            Stop($"it's over {limits.MaxBytes / (1024 * 1024)} MB");
            return;
        }

        var executable = (File.GetUnixFileMode(source) & UnixFileMode.UserExecute) != 0;
        using var output = new FileStream(destination, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        // No more than the size checked, should the file grow meanwhile.
        var buffer = new byte[81920];
        long copied = 0;
        while (copied < length)
        {
            var read = RandomAccess.Read(source, buffer.AsSpan(0, (int)Math.Min(buffer.Length, length - copied)),
                copied);
            if (read == 0)
                break;
            output.Write(buffer, 0, read);
            copied += read;
        }
        File.SetUnixFileMode(output.SafeFileHandle, executable ? Executable : Readable);
        _bytes += copied;
        _files++;
    }

    /// <summary>
    /// Resolves <paramref name="path"/>, an absolute path, one component at a time, following each symlink on the
    /// way and checking every directory it passes through and every symlink it follows.
    /// </summary>
    /// <param name="path">The path to resolve.</param>
    /// <param name="checkConfig">
    /// Whether a symlink on the way, or the target, inside ~/.config/pen outside the seed is refused. Off only for
    /// the seed itself, which is checked by its caller.
    /// </param>
    /// <param name="resolved">The real path, what's there, and each directory on the way from /.</param>
    /// <param name="refusal">Why it's refused, for a warning.</param>
    /// <remarks>
    /// The walk keeps the real directories from / to where it is. Each is checked as it's entered, so a symlink met
    /// later is checked by the directory holding it, and "..", which only drops the last of them, needs no check.
    /// A target that starts with / starts the walk again from /. No path is ever resolved by realpath, which would
    /// hide the symlinks on the way.
    /// </remarks>
    private bool TryResolve(
        string path,
        bool checkConfig,
        [NotNullWhen(true)] out Resolution? resolved,
        [NotNullWhen(false)] out string? refusal)
    {
        resolved = null;
        var pending = new Stack<string>(path.Split('/').Reverse());
        var chain = new List<(string Name, FileStatus Status)>();
        var hops = 0;
        while (pending.TryPop(out var part))
        {
            if (part is "" or ".")
                continue;
            if (part == "..")
            {
                if (chain.Count > 0)
                    chain.RemoveAt(chain.Count - 1);
                continue;
            }

            var at = "/" + string.Join('/', chain.Select(step => step.Name).Append(part));
            if (Native.Stat(at, follow: false) is not { } status)
            {
                refusal = $"{Out.Field(host.Display(at))} doesn't exist or can't be read";
                return false;
            }
            if (status.IsSymlink)
            {
                if (++hops > MaxLinkHops)
                {
                    refusal = $"it goes through more than {MaxLinkHops} symlinks (a loop, say)";
                    return false;
                }
                if (checkConfig && IsInConfigOutsideSeed(chain.Select(step => step.Status)))
                {
                    refusal = $"it goes through {Out.Field(host.Display(at))}, a symlink in " +
                        $"{Out.Field(host.Display(host.ConfigDir))}, which holds your config";
                    return false;
                }
                if (Native.ReadLink(at) is not { } bytes || StrictUtf8.DecodeOrNull(bytes) is not { } target)
                {
                    refusal = $"the symlink {Out.Field(host.Display(at))} can't be read";
                    return false;
                }
                if (target.StartsWith('/'))
                    chain.Clear();
                foreach (var targetPart in target.Split('/').Reverse())
                    pending.Push(targetPart);
                continue;
            }
            if (trees.IsRoot(status))
            {
                refusal = $"it leads into {Out.Field(host.Display(at))}, which a sandbox writes";
                return false;
            }
            if (pending.Any(next => next is not ("" or ".")) && !status.IsDirectory)
            {
                refusal = $"{Out.Field(host.Display(at))} isn't a directory";
                return false;
            }
            chain.Add((part, status));
        }

        if (chain.Count == 0)
        {
            refusal = "it leads to /";
            return false;
        }
        var statuses = chain.Select(step => step.Status).ToList();
        var real = "/" + string.Join('/', chain.Select(step => step.Name));
        if (checkConfig && IsInConfigOutsideSeed(statuses))
        {
            refusal = $"it leads into {Out.Field(host.Display(host.ConfigDir))}, which holds your config";
            return false;
        }
        resolved = new(real, statuses[^1], statuses, hops > 0);
        refusal = null;
        return true;
    }

    /// <summary>
    /// Finds why an entry, reached without a symlink from a directory that may be staged, mustn't be: it's one of the
    /// trees a sandbox writes, or ~/.config/pen (reached from a seed that holds it).
    /// </summary>
    /// <returns>Why, or null if it may be.</returns>
    private string? FindRefusal(FileStatus status)
    {
        if (trees.IsRoot(status))
            return "it's a directory a sandbox writes";
        if (_configDir is { } config && IsSame(status, config))
            return $"it's {Out.Field(host.Display(host.ConfigDir))}, which holds your config";
        return null;
    }

    /// <summary>
    /// Whether the directories <paramref name="chain"/>, from / down, are inside ~/.config/pen but not inside the
    /// seed below it.
    /// </summary>
    /// <remarks>
    /// The seed has to come after ~/.config/pen: a seed that holds ~/.config/pen, such as one linked to the home,
    /// doesn't make ~/.config/pen part of it.
    /// </remarks>
    private bool IsInConfigOutsideSeed(IEnumerable<FileStatus> chain)
    {
        if (_configDir is not { } config)
            return false;
        var inConfig = false;
        foreach (var step in chain)
        {
            if (IsSame(step, config))
                inConfig = true;
            else if (inConfig && _seed is { } seed && IsSame(step, seed))
                return false;
        }
        return inConfig;
    }

    /// <summary>Whether two statuses are of the same file, by device and inode.</summary>
    private static bool IsSame(FileStatus first, FileStatus second) =>
        first.Device == second.Device && first.Inode == second.Inode;

    /// <summary>Whether an entry named <paramref name="name"/> is a .git, in any case, which is never staged.</summary>
    /// <remarks>
    /// A seed that links in a clone (a skills dir, say) would otherwise put a repo in every sandbox home: the
    /// session-end tripwire would take it for one the agent made, its history would use up the limits before what's
    /// wanted, and its config (remote URLs can hold tokens) would reach every sandbox. Whatever its type: a .git file
    /// or link makes a worktree or a repo too.
    /// </remarks>
    private static bool IsGitEntry(string name) => name.Equals(".git", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="relative"/> is one sync-seed.sh never copies, or a dir under .claude/projects that's
    /// neither the project dir's nor the main checkout's.
    /// </summary>
    internal bool IsFiltered(string relative)
    {
        if (Skipped.Contains(relative))
            return true;
        const string projects = ".claude/projects/";
        if (!relative.StartsWith(projects, StringComparison.Ordinal))
            return false;
        return !_projectsPrefixes.Any(prefix =>
            relative == prefix || relative.StartsWith(prefix + "/", StringComparison.Ordinal));
    }

    /// <summary>Creates a staged directory, readable by the sandbox user whatever the umask.</summary>
    private static void CreateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        File.SetUnixFileMode(path, Executable);
    }

    private void Skip(string relative, string reason) =>
        Warn($"skipping {Out.Field(relative.Length == 0 ? "the home seed" : relative)} from the home seed: {reason}");

    /// <summary>Stops staging, keeping what's staged so far.</summary>
    private void Stop(string reason)
    {
        _stopped = true;
        Warn($"staged only part of the home seed: {reason}; link less into it");
    }

    private void Warn(string message)
    {
        _warningCount++;
        if (_warnings.Count < MaxWarnings)
            _warnings.Add(message);
    }

    /// <summary>A resolved path.</summary>
    /// <param name="Path">The real path, with no symlink in it.</param>
    /// <param name="Status">What's there.</param>
    /// <param name="Chain">What each directory from / down is, ending with <paramref name="Status"/>.</param>
    /// <param name="FollowedLink">Whether any symlink was followed to get there.</param>
    private sealed record Resolution(
        string Path,
        FileStatus Status,
        IReadOnlyList<FileStatus> Chain,
        bool FollowedLink);
}

/// <summary>How much of the home seed is staged for a session at most.</summary>
/// <param name="MaxBytes">The most bytes of files.</param>
/// <param name="MaxEntries">The most files and directories, each counted once it's past the skip list.</param>
internal sealed record SeedLimits(long MaxBytes, int MaxEntries)
{
    /// <summary>Gets the limits sessions use: 256 MB and 20,000 entries, so no big linked tree stalls one.</summary>
    public static SeedLimits Default { get; } = new(256L * 1024 * 1024, 20_000);
}

/// <summary>What staging the home seed did.</summary>
/// <param name="Warnings">The warnings to show, the last one counting any more there were.</param>
/// <param name="Files">How many files were staged.</param>
/// <param name="Bytes">How many bytes they hold.</param>
internal sealed record SeedStagingResult(IReadOnlyList<string> Warnings, int Files, long Bytes);
