using System.Diagnostics.CodeAnalysis;
using Pen.Homes;
using Pen.Platform;
using Pen.Projects;
using Pen.Shared.Text;

namespace Pen.Configuration;

/// <summary>
/// Copies one source of a sandbox home into a directory of its own: the home seed (~/.config/pen/home), or the files
/// and directories user config selects from the user's home (<c>[home].inherit</c>), following their symlinks but
/// never into a directory a sandbox writes, and leaving out what no sandbox home inherits.
/// </summary>
/// <remarks>
/// <para>
/// A symlink a sandbox makes resolves on the host. Without the link rule, a planted <c>x.md -&gt; ~/.ssh/id_ed25519</c>
/// in another repo's shared skills dir, or a directory there swapped for a link to ~/.ssh, would copy the key into
/// every sandbox. So a link is refused when its target, or any directory or symlink on the way to it, is inside one of
/// the <see cref="SandboxTrees"/>, or inside ~/.config/pen (outside the seed, for the seed: config.toml holds
/// secrets). That holds for every link, inside linked directories too, and for every directory on the way to a
/// selected path; a real directory that is one of the trees, or ~/.config/pen, is refused as well.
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
/// What no sandbox home inherits is absent from the layer staged: each path <see cref="HomeExclusions"/> names, by its
/// path in the layer, and by what the seed, a selection, an entry or a symlink is or resolves to (its real path under
/// the home or the seed, a <c>.git</c> on the way, and every directory on the way and the target itself by device and
/// inode against what was at each excluded path in the home as staging began, so another spelling, a link, or a hard
/// link to an excluded file itself can't slip past), and by name in the directory that held each excluded path as
/// staging began, however that directory is reached, so a file replaced or created there meanwhile is left out too.
/// A hard link to a file inside an excluded directory isn't caught:
/// nothing ties it to the directory, and only the user can make one. In the seed alone,
/// .claude.json and .claude/projects are absent too, by path before they're looked at, with a warning each: the seed
/// once gave only .claude.json's MCP server map and this project's memory, and copying either whole would share far
/// more. A selection in user config copies them like any other path.
/// </para>
/// <para>
/// What can't be staged in full is unknown in the layer, never absent (<see cref="SeedStagingResult.Problems"/>): a
/// broken or refused link, a denied read, a file that changed while it was copied, a path past the limits, two names
/// in a directory that are one once case and Unicode normalization are folded (both are unknown), and a directory
/// whose listing can't be read in full (its subtree). A missing seed, or a selected path with nothing there, is absent
/// where each link on the way leads to a directory; a link on the way that's dangling or leads to a file makes it
/// unknown, and the seed unknown as a whole.
/// </para>
/// <para>
/// Staging writes only below the destination, by path, so the destination must be in a directory no sandbox writes. It
/// makes what it copies readable (directories 755, files 644, or 755 when the user execute bit is set), and stops past
/// <see cref="SeedLimits.MaxBytes"/> or <see cref="SeedLimits.MaxEntries"/>. A problem with a source only warns:
/// staging throws only if the destination can't be created (a full disk, say). An instance stages one source.
/// </para>
/// </remarks>
/// <param name="host">The host.</param>
/// <param name="trees">The directories a sandbox writes.</param>
/// <param name="limits">How much is staged at most.</param>
internal sealed class SeedStaging(HostEnv host, SandboxTrees trees, SeedLimits limits)
{
    /// <summary>The most symlinks one resolution follows, as Linux's own limit (40) for a path.</summary>
    private const int MaxLinkHops = 40;

    /// <summary>The deepest directory staged, so a deep tree can't run Pen out of stack.</summary>
    private const int MaxDepth = 128;

    /// <summary>How many warnings the result lists, then a count of the rest.</summary>
    private const int MaxWarnings = 20;

    /// <summary>The seed's .claude.json, which only a selection in user config copies.</summary>
    private const string ClaudeJson = ".claude.json";

    /// <summary>Claude Code's memory of every project, which only a selection in user config copies.</summary>
    private const string ClaudeProjects = ".claude/projects";

    private const UnixFileMode Readable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead
        | UnixFileMode.OtherRead;

    private const UnixFileMode Executable = Readable | UnixFileMode.UserExecute | UnixFileMode.GroupExecute
        | UnixFileMode.OtherExecute;

    private readonly List<string> _warnings = [];
    private readonly Dictionary<string, SourceProblem> _problems = new(StringComparer.Ordinal);
    private readonly HashSet<(ulong Device, ulong Inode)> _ancestors = [];
    private readonly Dictionary<(ulong Device, ulong Inode), HomeExclusion> _excluded = [];
    private readonly Dictionary<(ulong Device, ulong Inode, string Name), HomeExclusion> _excludedNames = [];
    private bool _used;
    private HomeLayer _layer = HomeLayer.Seed;
    private FileStatus? _configDir;
    private FileStatus? _seed;
    private string? _seedPath;
    private FileStatus? _home;
    private string _homePath = "/";
    private int _warningCount;
    private string? _firstGitEntry;
    private int _gitEntries;
    private int _entries;
    private int _files;
    private long _bytes;
    private bool _stopped;

    /// <summary>
    /// Gets what runs with a file's path in the layer once it's opened and found to be the file checked, before it's
    /// read: a test's way to change the source while it's staged.
    /// </summary>
    internal Action<string>? Opened { get; init; }

    /// <summary>Gets where a warning says a skipped path is from.</summary>
    private string Source => _layer == HomeLayer.Seed ? "the home seed" : "your home";

    /// <summary>Gets what a warning about the whole source names it.</summary>
    private string Subject => _layer == HomeLayer.Seed ? "the home seed" : "what [home].inherit selects";

    /// <summary>
    /// Stages the seed into <paramref name="destination"/>, which it creates and which must not exist yet.
    /// </summary>
    /// <remarks>Problems with the seed are warnings and unknown paths; only creating the destination throws.
    /// </remarks>
    /// <returns>What was staged, and the warnings to show.</returns>
    /// <exception cref="IOException">The destination exists already, or can't be created.</exception>
    /// <exception cref="UnauthorizedAccessException">The destination can't be created.</exception>
    /// <exception cref="InvalidOperationException">The instance has staged a source already.</exception>
    public SeedStagingResult StageSeed(string destination)
    {
        Use();
        _layer = HomeLayer.Seed;
        CreateNewDirectory(destination);
        try
        {
            CopySeed(destination);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Unavailable($"couldn't stage all of the home seed: {Out.Describe(exception)}", SourceProblem.Unreadable);
        }
        return ToResult(destination, secretsCaution: false);
    }

    /// <summary>
    /// Stages the paths <paramref name="selections"/> name in the user's home into <paramref name="destination"/>,
    /// each at its own path, creating the destination, which must not exist yet.
    /// </summary>
    /// <param name="selections">The <c>[home].inherit</c> entries in user config.</param>
    /// <param name="destination">Where to stage them.</param>
    /// <remarks>Problems with a selection are warnings and unknown paths; only creating the destination throws.
    /// </remarks>
    /// <returns>What was staged, and the warnings to show.</returns>
    /// <exception cref="IOException">The destination exists already, or can't be created.</exception>
    /// <exception cref="UnauthorizedAccessException">The destination can't be created.</exception>
    /// <exception cref="InvalidOperationException">The instance has staged a source already.</exception>
    public SeedStagingResult StageInherited(IReadOnlyList<HomeSelection> selections, string destination)
    {
        Use();
        _layer = HomeLayer.Inherited;
        CreateNewDirectory(destination);
        if (selections.Count == 0)
            return ToResult(destination, secretsCaution: false);
        try
        {
            CopySelections(selections, destination);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Unavailable($"couldn't stage all the files inherited from your home: {Out.Describe(exception)}",
                SourceProblem.Unreadable);
        }
        return ToResult(destination, secretsCaution: true);
    }

    /// <summary>Marks the instance used, as what it found about one source would mislead a second.</summary>
    private void Use()
    {
        if (_used)
            throw new InvalidOperationException("A SeedStaging stages one source; use a new one for another.");
        _used = true;
    }

    private SeedStagingResult ToResult(string destination, bool secretsCaution)
    {
        // The .git line comes first and isn't capped, so the count of capped warnings that follows them is about them.
        List<string> warnings = [];
        if (_firstGitEntry is not null)
        {
            var more = _gitEntries > 1 ? $" and {_gitEntries - 1} more .git entries" : "";
            warnings.Add($"skipping {Out.Field(_firstGitEntry)}{more} from {Source}: a repo's .git never " +
                "reaches a sandbox home");
        }
        warnings.AddRange(_warnings);
        if (_warningCount > _warnings.Count)
            warnings.Add($"… and {_warningCount - _warnings.Count} more about {Subject}");
        return new()
        {
            Layer = _layer,
            Directory = destination,
            Problems = new Dictionary<string, SourceProblem>(_problems, StringComparer.Ordinal),
            Warnings = warnings,
            Files = _files,
            Bytes = _bytes,
            SecretsCaution = secretsCaution,
        };
    }

    /// <summary>Resolves the seed and copies it, if there's one.</summary>
    private void CopySeed(string destination)
    {
        if (!Native.CanStat)
        {
            if (PathChecks.ExistsOrIsLink(host.SeedDir))
            {
                Unavailable("the home seed isn't used: Pen can't check its symlinks safely on this platform",
                    SourceProblem.UnsafeLink);
            }
            return;
        }
        var shown = Out.Field(host.Display(host.SeedDir));
        if (!TryFindHome(out var homeRefusal))
        {
            Unavailable($"the home seed {shown} isn't used: your home {homeRefusal}", SourceProblem.Unreadable);
            return;
        }
        // From the home's real path, so only a symlink below it counts as one on the seed's way.
        var seedDir = Path.Combine(_homePath, Path.GetRelativePath(host.Home, host.SeedDir));
        if (Native.Stat(seedDir, follow: false, out var missing) is not { } entry)
        {
            if (!missing)
                Unavailable($"the home seed {shown} isn't used: it can't be read", SourceProblem.Unreadable);
            else if (!TryResolve(seedDir, checkConfig: false, out _, out var gone) && !gone.Missing)
                Unavailable($"the home seed {shown} isn't used: {gone.Reason}", gone.Problem);
            return;
        }

        var linkProblem = entry.IsSymlink ? SourceProblem.UnsafeLink : SourceProblem.Unreadable;
        if (entry.IsSymlink && !trees.IsComplete)
        {
            Unavailable($"the home seed {shown} isn't used: it's a symlink, and {DescribeIncompleteTrees()}",
                SourceProblem.UnsafeLink);
            return;
        }
        if (!TryResolve(seedDir, checkConfig: false, out var seed, out var refusal))
        {
            Unavailable($"the home seed {shown} isn't used: {refusal.Reason}", linkProblem);
            return;
        }
        if (seed.FollowedLink && !trees.IsComplete)
        {
            Unavailable($"the home seed {shown} isn't used: it goes through a symlink, and " +
                DescribeIncompleteTrees(), SourceProblem.UnsafeLink);
            return;
        }
        if (!seed.Status.IsDirectory)
        {
            Unavailable($"the home seed {shown} isn't used: it isn't a directory", linkProblem);
            return;
        }
        if (FindExclusion(seed) is { } excluded)
        {
            // Left out as a selection of it would be: absent, not unknown, as it's never staged.
            Warn($"the home seed {shown} isn't used: {DescribeExcludedTarget(seed, excluded)}");
            return;
        }
        if (entry.IsSymlink && _configDir is { } config && seed.Chain.Any(step => IsSame(step.Status, config)))
        {
            Unavailable($"the home seed {shown} isn't used: it links into " +
                $"{Out.Field(host.Display(host.ConfigDir))}, which holds your config", SourceProblem.UnsafeLink);
            return;
        }

        _seed = seed.Status;
        _seedPath = seed.Path;
        CopyDirectory(seed.Path, seed.Status, HomePath.Root, destination);
    }

    /// <summary>Copies each selection that's there, at its own path.</summary>
    private void CopySelections(IReadOnlyList<HomeSelection> selections, string destination)
    {
        if (!Native.CanStat)
        {
            Unavailable("no files are inherited from your home: Pen can't check their symlinks safely on this " +
                "platform", SourceProblem.UnsafeLink);
            return;
        }
        if (!TryFindHome(out var homeRefusal))
        {
            Unavailable($"no files are inherited from your home: it {homeRefusal}", SourceProblem.Unreadable);
            return;
        }

        // Each directory on the way to a selection, by its folded spelling, as the first selection through it has it.
        var spellings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var selection in selections)
        {
            if (_stopped)
            {
                Unknown(destination, selection.Path, SourceProblem.StagingLimit);
                continue;
            }
            CopySelection(selection, destination, spellings);
        }
    }

    /// <summary>Copies one selection, from the user's home to the same path in <paramref name="destination"/>.
    /// </summary>
    private void CopySelection(HomeSelection selection, string destination, Dictionary<string, string> spellings)
    {
        var relative = selection.Path;
        foreach (var ancestor in HomePath.EnumerateAncestors(relative))
        {
            // A home that folds names has one directory for both: staging either would put it under the other's name.
            if (spellings.TryGetValue(FoldName(ancestor), out var other) && other != ancestor)
            {
                Unknown(destination, relative, SourceProblem.Collision);
                Skip(relative, $"{Out.Field(ancestor)} is {Out.Field(other)} in another selection, spelled another " +
                    "way, which is one directory where a file system folds names");
                return;
            }
        }

        // From the home's real path, so only a symlink below it counts as one on the selection's way.
        if (!TryResolve(Path.Combine(_homePath, relative), checkConfig: true, out var resolved, out var refusal))
        {
            if (refusal.Missing)
                return;
            Unknown(destination, relative, refusal.Problem);
            Skip(relative, refusal.Reason);
            return;
        }
        if (resolved.FollowedLink && !trees.IsComplete)
        {
            Unknown(destination, relative, SourceProblem.UnsafeLink);
            Skip(relative, $"it goes through a symlink, and {DescribeIncompleteTrees()}");
            return;
        }
        if (FindExclusion(resolved) is { } excluded)
        {
            Skip(relative, DescribeExcludedTarget(resolved, excluded));
            return;
        }
        if (selection.IsDirectory && !resolved.Status.IsDirectory)
        {
            Unknown(destination, relative, SourceProblem.Unreadable);
            Skip(relative, "it's selected as a directory (with a trailing /), but it isn't one");
            return;
        }

        foreach (var ancestor in HomePath.EnumerateAncestors(relative))
            spellings.TryAdd(FoldName(ancestor), ancestor);
        CreateParents(destination, relative);
        if (++_entries > limits.MaxEntries)
        {
            Stop($"it has over {limits.MaxEntries:N0} files and directories");
            Problem(relative, SourceProblem.StagingLimit);
            return;
        }
        try
        {
            CopyResolved(resolved.Path, resolved.Status, relative, Path.Combine(destination, relative));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Problem(relative, SourceProblem.Unreadable);
            Skip(relative, $"it couldn't be copied ({Out.Describe(exception)})");
        }
    }

    /// <summary>
    /// Resolves the user's home, which links in the seed and in selections are checked against, and finds what's at
    /// each excluded path in it and Pen's config dir.
    /// </summary>
    /// <remarks>
    /// Each excluded path is also kept by the directory that holds it (device and inode, following links) and its
    /// folded name, so a file there that's replaced or created while staging runs is left out whatever spelling the
    /// walk reaches that directory by: a link to where a linked ~/.codex leads, a firmlink, a selected dotfiles dir
    /// that ~/.claude links into.
    /// </remarks>
    /// <param name="refusal">Why it can't be resolved, as the rest of a sentence about it.</param>
    private bool TryFindHome([NotNullWhen(false)] out string? refusal)
    {
        if (!TryResolve(host.Home, checkConfig: false, out var home, out var homeRefusal) || !home.Status.IsDirectory)
        {
            refusal = homeRefusal is null ? "isn't a directory" : $"can't be resolved: {homeRefusal.Reason}";
            return false;
        }
        _home = home.Status;
        _homePath = home.Path;
        _configDir = Native.Stat(host.ConfigDir, follow: true);
        foreach (var excluded in HomeExclusions.All)
        {
            // Pen's config dir has rules of its own, which let the seed inside it link within itself.
            if (Native.Stat(Path.Combine(home.Path, excluded.Path), follow: true) is { } status
                && (_configDir is not { } config || !IsSame(status, config)))
            {
                _excluded.TryAdd((status.Device, status.Inode), excluded);
            }
            if (IsPensConfig(excluded))
                continue;
            var parent = HomePath.GetParent(excluded.Path);
            if (Native.Stat(Path.Combine(home.Path, parent), follow: true) is { IsDirectory: true } holder)
            {
                _excludedNames.TryAdd((holder.Device, holder.Inode, FoldName(HomePath.GetName(excluded.Path))),
                    excluded);
            }
        }
        refusal = null;
        return true;
    }

    /// <summary>
    /// Copies the entries of <paramref name="dir"/>, a real path with no symlink in it, into
    /// <paramref name="destination"/>, which exists.
    /// </summary>
    /// <param name="dir">The directory to copy.</param>
    /// <param name="status">What <paramref name="dir"/> is, for the loop guard.</param>
    /// <param name="relative">Its path in the layer, <see cref="HomePath.Root"/> for the seed itself.</param>
    /// <param name="destination">Where its entries go.</param>
    private void CopyDirectory(string dir, FileStatus status, string relative, string destination)
    {
        _ancestors.Add((status.Device, status.Inode));
        try
        {
            // Names alone, so nothing in it is stat'ed before it's checked. One more than is left, so a source over
            // the limit is noticed.
            var requested = Math.Max(1, limits.MaxEntries - _entries + 1);
            var names = Native.ListNames(dir, requested);
            if (names is null)
            {
                Problem(relative, SourceProblem.IncompleteListing);
                Skip(relative, "it couldn't be listed");
                return;
            }
            var kept = KeepStaged(names, status, relative);
            foreach (var name in kept)
            {
                var entryRelative = HomePath.Join(relative, name);
                if (!_stopped && ++_entries > limits.MaxEntries)
                    Stop($"it has over {limits.MaxEntries:N0} files and directories");
                if (_stopped)
                {
                    Problem(entryRelative, SourceProblem.StagingLimit);
                    continue;
                }
                CopyEntry(Path.Combine(dir, name), entryRelative, Path.Combine(destination, name));
            }
            // The listing is capped before the filters, so a full one may have left out names that would be staged.
            if (names.Count >= requested)
            {
                Problem(relative, SourceProblem.IncompleteListing);
                if (!_stopped)
                {
                    Warn($"staged only part of {Out.Field(relative.Length == 0 ? Subject : relative)}: it lists " +
                        $"more names than Pen reads near the limit of {limits.MaxEntries:N0} files and directories");
                }
            }
        }
        finally
        {
            _ancestors.Remove((status.Device, status.Inode));
        }
    }

    /// <summary>
    /// Picks the names in a directory that are staged: not a .git, nothing excluded, not what the seed leaves out, and
    /// not one of two names that fold to one, which are unknown instead.
    /// </summary>
    /// <param name="names">The directory's names, as listed.</param>
    /// <param name="dir">What the directory is.</param>
    /// <param name="relative">The directory's path in the layer.</param>
    /// <returns>The names to stage, in ordinal order.</returns>
    private List<string> KeepStaged(IReadOnlyList<string> names, FileStatus dir, string relative)
    {
        List<string> candidates = [];
        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            var entryRelative = HomePath.Join(relative, name);
            if (IsGitEntry(name))
            {
                _firstGitEntry ??= entryRelative;
                _gitEntries++;
                continue;
            }
            if (FindNameProblem(name, entryRelative) is { } nameProblem)
            {
                // No home path names it, so it's left out of the layer rather than unknown in it.
                Skip(entryRelative, nameProblem);
                continue;
            }
            if (HomeExclusions.Find(entryRelative) is not null || IsLeftOutOfSeed(entryRelative))
                continue;
            if (FindExcludedName(dir, name) is { } excluded)
            {
                Skip(entryRelative, $"it's {Out.Field("~/" + excluded.Shown)} by another name, which " +
                    excluded.Reason);
                continue;
            }
            candidates.Add(name);
        }

        var colliding = FindCollisions(candidates);
        foreach (var name in colliding)
        {
            var entryRelative = HomePath.Join(relative, name);
            Problem(entryRelative, SourceProblem.Collision);
            Skip(entryRelative, "another name in its directory is the same where a file system folds case or " +
                "Unicode normalization");
        }
        return [.. candidates.Where(name => !colliding.Contains(name))];
    }

    /// <summary>Finds why no home path can name an entry, if none can.</summary>
    /// <param name="name">The entry's name, as listed: a byte that isn't UTF-8 is U+FFFD.</param>
    /// <param name="relative">Its path in the layer.</param>
    /// <returns>Why, for a warning, or null where a home path names it.</returns>
    internal static string? FindNameProblem(string name, string relative)
    {
        if (relative.Length > HomePath.MaxLength)
            return $"its path in the sandbox home is over {HomePath.MaxLength:N0} characters long";
        if (name.Contains('\uFFFD') || !HomePath.IsValid(relative))
            return "its name isn't valid UTF-8";
        return null;
    }

    /// <summary>
    /// Finds the names among <paramref name="names"/>, all in one directory, that are another's once case and Unicode
    /// normalization are folded (<see cref="FoldName"/>).
    /// </summary>
    /// <remarks>On a home that folds names, both would be written to one file: neither can stand for the other.
    /// </remarks>
    /// <returns>Every name that collides with another.</returns>
    internal static IReadOnlySet<string> FindCollisions(IEnumerable<string> names) =>
        names.GroupBy(FoldName, StringComparer.Ordinal).Where(group => group.Count() > 1)
            .SelectMany(group => group).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Whether <paramref name="relative"/> is .claude.json or .claude/projects in the seed, which are left out of it
    /// before they're looked at, warning that they are.
    /// </summary>
    private bool IsLeftOutOfSeed(string relative)
    {
        if (_layer != HomeLayer.Seed)
            return false;
        var folded = FoldName(relative);
        if (folded == ClaudeJson)
        {
            Skip(relative, "Pen no longer applies its MCP server map; to keep those servers, copy them into the " +
                ".claude.json in each sandbox home (pen home shows where)");
            return true;
        }
        if (folded == ClaudeProjects)
        {
            Skip(relative, "copying it would share every project's memory with every repo; to move a project's " +
                "memory into its sandbox home, copy it there by hand");
            return true;
        }
        return false;
    }

    /// <summary>Copies one entry, following it if it's a symlink the rules allow.</summary>
    /// <param name="path">The entry, in a directory with no symlink in its path.</param>
    /// <param name="relative">Its path in the layer.</param>
    /// <param name="destination">Where it goes, which doesn't exist yet.</param>
    private void CopyEntry(string path, string relative, string destination)
    {
        try
        {
            CopyEntryOrThrow(path, relative, destination);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Problem(relative, SourceProblem.Unreadable);
            Skip(relative, $"it couldn't be copied ({Out.Describe(exception)})");
        }
    }

    /// <summary>Copies one entry as <see cref="CopyEntry"/> does, throwing if a read or write fails.</summary>
    private void CopyEntryOrThrow(string path, string relative, string destination)
    {
        if (Native.Stat(path, follow: false, out var gone) is not { } status)
        {
            Problem(relative, gone ? SourceProblem.ChangedDuringCopy : SourceProblem.Unreadable);
            Skip(relative, gone ? "it was removed while Pen was copying it" : "it couldn't be read");
            return;
        }
        if (status.IsSymlink)
        {
            if (!trees.IsComplete)
            {
                Problem(relative, SourceProblem.UnsafeLink);
                Skip(relative, $"it's a symlink, and {DescribeIncompleteTrees()}");
                return;
            }
            if (!TryResolve(path, checkConfig: true, out var target, out var refusal))
            {
                Problem(relative, SourceProblem.UnsafeLink);
                Skip(relative, refusal.Reason);
                return;
            }
            if (FindExclusion(target) is { } excluded)
            {
                Skip(relative, DescribeExcludedTarget(target, excluded));
                return;
            }
            path = target.Path;
            status = target.Status;
        }
        else if (FindRefusal(status) is { } refusal)
        {
            Problem(relative, SourceProblem.Unreadable);
            Skip(relative, refusal);
            return;
        }
        else if (_excluded.TryGetValue((status.Device, status.Inode), out var excluded))
        {
            Skip(relative, $"it's {Out.Field("~/" + excluded.Shown)} by another name, which {excluded.Reason}");
            return;
        }
        else if (FindExclusionByPath(path) is { } byPath)
        {
            // What's at an excluded path now, in a directory a link led to, may not be what was there as staging
            // began: replaced by a rename, say.
            Skip(relative, $"it's {Out.Field(host.Display(path))}, and {Out.Field("~/" + byPath.Shown)} " +
                $"{byPath.Reason}, so Pen never copies it into a sandbox home");
            return;
        }
        CopyResolved(path, status, relative, destination);
    }

    /// <summary>Copies a directory or regular file at <paramref name="path"/>, a real path, checked as
    /// <paramref name="status"/>.</summary>
    private void CopyResolved(string path, FileStatus status, string relative, string destination)
    {
        if (status.IsDirectory)
        {
            if (_ancestors.Contains((status.Device, status.Inode)))
            {
                Problem(relative, SourceProblem.UnsafeLink);
                Skip(relative, "it leads back to a directory it's in");
                return;
            }
            if (_ancestors.Count >= MaxDepth)
            {
                Problem(relative, SourceProblem.StagingLimit);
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
            Problem(relative, SourceProblem.Unreadable);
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
            Problem(relative, SourceProblem.Unreadable);
            Skip(relative, "it can't be opened as a regular file");
            return;
        }
        // The open went by name: only the descriptor shows it reached the file that was checked.
        if (Native.StatOpenFile(source) is not { IsRegularFile: true } before || !IsSame(before, status))
        {
            Problem(relative, SourceProblem.ChangedDuringCopy);
            Skip(relative, "it changed while Pen was copying it");
            return;
        }
        Opened?.Invoke(relative);
        var length = RandomAccess.GetLength(source);
        if (_bytes + length > limits.MaxBytes)
        {
            Stop($"it's over {limits.MaxBytes / (1024 * 1024)} MB");
            Problem(relative, SourceProblem.StagingLimit);
            return;
        }

        var executable = (File.GetUnixFileMode(source) & UnixFileMode.UserExecute) != 0;
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        };
        long copied = 0;
        using (var output = new FileStream(destination, options))
        {
            // No more than the size checked, should the file grow meanwhile.
            var buffer = new byte[81920];
            while (copied < length)
            {
                var read = RandomAccess.Read(source,
                    buffer.AsSpan(0, (int)Math.Min(buffer.Length, length - copied)), copied);
                if (read == 0)
                    break;
                output.Write(buffer, 0, read);
                copied += read;
            }
            File.SetUnixFileMode(output.SafeFileHandle, executable ? Executable : Readable);
        }
        _bytes += copied;
        // A write meanwhile changes the size or a time: what was copied may be part old and part new.
        if (copied != length || Native.StatOpenFile(source) is not { } after || !IsUnchanged(before, after))
        {
            File.Delete(destination);
            Problem(relative, SourceProblem.ChangedDuringCopy);
            Skip(relative, "it changed while Pen was copying it");
            return;
        }
        _files++;
    }

    /// <summary>
    /// Resolves <paramref name="path"/>, an absolute path, one component at a time, following each symlink on the
    /// way and checking every directory it passes through and every symlink it follows.
    /// </summary>
    /// <param name="path">The path to resolve.</param>
    /// <param name="checkConfig">
    /// Whether a symlink on the way, or the target, inside ~/.config/pen (outside the seed, once the seed is known) is
    /// refused. Off only for the seed itself and the home, which their callers check.
    /// </param>
    /// <param name="resolved">The real path, what's there, and each directory on the way from /.</param>
    /// <param name="refusal">Why it's refused, for a warning, and whether nothing is there.</param>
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
        [NotNullWhen(false)] out Refusal? refusal)
    {
        resolved = null;
        // Each component with whether a symlink's target put it there rather than the caller's path.
        var pending = new Stack<(string Part, bool FromLink)>(path.Split('/').Reverse().Select(part => (part, false)));
        var chain = new List<Step>();
        var hops = 0;
        while (pending.TryPop(out var next))
        {
            var (part, fromLink) = next;
            if (part is "" or ".")
                continue;
            if (part == "..")
            {
                if (chain.Count > 0)
                    chain.RemoveAt(chain.Count - 1);
                continue;
            }

            var at = "/" + string.Join('/', chain.Select(step => step.Name).Append(part));
            var problem = hops > 0 ? SourceProblem.UnsafeLink : SourceProblem.Unreadable;
            if (Native.Stat(at, follow: false, out var missing) is not { } status)
            {
                // Nothing at a component of the caller's path is confirmed absence, as every symlink before it led
                // to a directory; nothing at one a symlink's target names is a broken link.
                refusal = new($"{Out.Field(host.Display(at))} doesn't exist or can't be read", problem,
                    missing && !fromLink);
                return false;
            }
            if (status.IsSymlink)
            {
                if (++hops > MaxLinkHops)
                {
                    refusal = new($"it goes through more than {MaxLinkHops} symlinks (a loop, say)",
                        SourceProblem.UnsafeLink, Missing: false);
                    return false;
                }
                if (checkConfig && IsInConfigOutsideSeed(chain.Select(step => step.Status)))
                {
                    refusal = new($"it goes through {Out.Field(host.Display(at))}, a symlink in " +
                        $"{Out.Field(host.Display(host.ConfigDir))}, which holds your config", SourceProblem.UnsafeLink,
                        Missing: false);
                    return false;
                }
                if (Native.ReadLink(at) is not { } bytes || StrictUtf8.DecodeOrNull(bytes) is not { } target)
                {
                    refusal = new($"the symlink {Out.Field(host.Display(at))} can't be read", SourceProblem.UnsafeLink,
                        Missing: false);
                    return false;
                }
                if (target.StartsWith('/'))
                    chain.Clear();
                foreach (var targetPart in target.Split('/').Reverse())
                    pending.Push((targetPart, true));
                continue;
            }
            if (trees.IsRoot(status))
            {
                refusal = new($"it leads into {Out.Field(host.Display(at))}, which a sandbox writes",
                    hops > 0 ? SourceProblem.UnsafeLink : SourceProblem.Unreadable, Missing: false);
                return false;
            }
            if (pending.Any(later => later.Part is not ("" or ".")) && !status.IsDirectory)
            {
                // A file on the way at a component of the caller's path holds nothing: the path is absent. One a
                // symlink's target names is a link that doesn't lead where the path goes on.
                refusal = new($"{Out.Field(host.Display(at))} isn't a directory", problem, Missing: !fromLink);
                return false;
            }
            chain.Add(new(part, status));
        }

        if (chain.Count == 0)
        {
            refusal = new("it leads to /", SourceProblem.UnsafeLink, Missing: false);
            return false;
        }
        var real = "/" + string.Join('/', chain.Select(step => step.Name));
        if (checkConfig && IsInConfigOutsideSeed(chain.Select(step => step.Status)))
        {
            refusal = new($"it leads into {Out.Field(host.Display(host.ConfigDir))}, which holds your config",
                hops > 0 ? SourceProblem.UnsafeLink : SourceProblem.Unreadable, Missing: false);
            return false;
        }
        resolved = new(real, chain[^1].Status, chain, hops > 0);
        refusal = null;
        return true;
    }

    /// <summary>
    /// Finds what excludes a resolved path: a .git on the way, a directory on the way or the target itself that's an
    /// excluded path in the home (by device and inode), or its path under the home or the seed, by name.
    /// </summary>
    /// <returns>What excludes it, or null where nothing does.</returns>
    private HomeExclusion? FindExclusion(Resolution resolved)
    {
        for (var index = 0; index < resolved.Chain.Count; index++)
        {
            var step = resolved.Chain[index];
            if (IsGitEntry(step.Name))
                return HomeExclusions.GitEntry;
            if (_excluded.TryGetValue((step.Status.Device, step.Status.Inode), out var excluded))
                return excluded;
            if (index > 0 && FindExcludedName(resolved.Chain[index - 1].Status, step.Name) is { } byName)
                return byName;
        }
        foreach (var root in new[] { _home, _seed })
        {
            if (root is null || FindRelative(resolved.Chain, root.Value) is not { } relative)
                continue;
            if (HomeExclusions.Find(relative) is { } byName && !IsPensConfig(byName))
                return byName;
        }
        return null;
    }

    /// <summary>
    /// Finds what excludes an entry named <paramref name="name"/> in <paramref name="dir"/>: the directory holds an
    /// excluded path as staging began, under that name once folded.
    /// </summary>
    private HomeExclusion? FindExcludedName(FileStatus dir, string name) =>
        _excludedNames.GetValueOrDefault((dir.Device, dir.Inode, FoldName(name)));

    /// <summary>
    /// Finds what excludes <paramref name="path"/>, a real path, by its path under the home or the seed, by name,
    /// comparing them once case and Unicode normalization are folded.
    /// </summary>
    /// <returns>What excludes it, or null where nothing does.</returns>
    private HomeExclusion? FindExclusionByPath(string path)
    {
        var folded = FoldName(path);
        foreach (var root in new[] { _homePath, _seedPath })
        {
            if (root is null)
                continue;
            var prefix = FoldName(root).TrimEnd('/') + "/";
            if (!folded.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            if (HomeExclusions.Find(folded[prefix.Length..]) is { } byName && !IsPensConfig(byName))
                return byName;
        }
        return null;
    }

    /// <summary>
    /// Gets the path, below the last directory on <paramref name="chain"/> that's <paramref name="root"/>, of where it
    /// ends.
    /// </summary>
    /// <returns>The path relative to <paramref name="root"/>, or null where the chain doesn't pass below it.</returns>
    private static string? FindRelative(IReadOnlyList<Step> chain, FileStatus root)
    {
        for (var index = chain.Count - 2; index >= 0; index--)
        {
            if (IsSame(chain[index].Status, root))
                return string.Join('/', chain.Skip(index + 1).Select(step => step.Name));
        }
        return null;
    }

    /// <summary>Whether <paramref name="excluded"/> is Pen's config dir, which links are checked against apart.
    /// </summary>
    private bool IsPensConfig(HomeExclusion excluded) =>
        Path.Combine(host.Home, excluded.Path) == host.ConfigDir;

    private string DescribeExcludedTarget(Resolution resolved, HomeExclusion excluded) =>
        $"it leads to {Out.Field(host.Display(resolved.Path))}, and {Out.Field("~/" + excluded.Shown)} " +
        $"{excluded.Reason}, so Pen never copies it into a sandbox home";

    private string DescribeIncompleteTrees() =>
        $"Pen couldn't read {Out.Field(host.Display(trees.Unreadable[0]))}, so it doesn't know every directory a " +
        "sandbox writes";

    /// <summary>
    /// Finds why an entry, reached without a symlink from a directory that may be staged, mustn't be: it's one of the
    /// trees a sandbox writes, or ~/.config/pen (reached from a seed or a selection that holds it).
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
    /// seed below it, which only a seed being staged has.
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

    /// <summary>Whether a file's size and times are as they were, so nothing wrote it between the two looks.</summary>
    private static bool IsUnchanged(FileStatus before, FileStatus after) =>
        before.Size == after.Size && before.ModifiedTime == after.ModifiedTime
        && before.ChangedTime == after.ChangedTime;

    /// <summary>Whether an entry named <paramref name="name"/> is a .git, in any case, which is never staged.</summary>
    /// <remarks>
    /// A source that links in a clone (a skills dir, say) would otherwise put a repo in every sandbox home: the
    /// session-end tripwire would take it for one the agent made, its history would use up the limits before what's
    /// wanted, and its config (remote URLs can hold tokens) would reach every sandbox. Whatever its type: a .git file
    /// or link makes a worktree or a repo too.
    /// </remarks>
    private static bool IsGitEntry(string name) => HomeSelection.FoldCase(name) == HomeExclusions.GitEntry.Path;

    /// <summary>
    /// Folds a name or path as a file system that folds names might: Unicode normalization form C where Pen can
    /// normalize, then case (<see cref="HomeSelection.FoldCase"/>).
    /// </summary>
    private static string FoldName(string name)
    {
        try
        {
            return HomeSelection.FoldCase(Native.NormalizeFormC(name));
        }
        catch (OutOfMemoryException)
        {
            // CoreFoundation couldn't make the string: case alone is still folded.
            return HomeSelection.FoldCase(name);
        }
    }

    /// <summary>Creates a staging destination in its existing parent, failing where anything has its name already (a
    /// symlink included, never followed), so nothing staged lands in a tree made by someone else.</summary>
    /// <exception cref="IOException">Something has its name, or its parent can't be opened.</exception>
    private static void CreateNewDirectory(string destination)
    {
        using var parent = Native.OpenDirectoryToSearch(Paths.GetParent(destination))
            ?? throw new IOException($"{Paths.GetParent(destination)} can't be opened");
        if (!Native.MakeDirectoryIn(parent, Path.GetFileName(destination), Executable))
            throw new IOException($"{destination} exists already");
        File.SetUnixFileMode(destination, Executable);
    }

    /// <summary>Creates a staged directory, readable whatever the umask (its private parent keeps others out).
    /// </summary>
    private static void CreateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        File.SetUnixFileMode(path, Executable);
    }

    /// <summary>
    /// Makes the directories on the way to <paramref name="relative"/> in <paramref name="destination"/>, so what's
    /// recorded about it is about it alone.
    /// </summary>
    private static void CreateParents(string destination, string relative)
    {
        foreach (var ancestor in HomePath.EnumerateAncestors(relative))
        {
            var path = Path.Combine(destination, ancestor);
            if (!Directory.Exists(path))
                CreateDirectory(path);
        }
    }

    /// <summary>Records <paramref name="relative"/>, a selection, as unknown, with the directories on its way.
    /// </summary>
    private void Unknown(string destination, string relative, SourceProblem problem)
    {
        try
        {
            CreateParents(destination, relative);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The layer takes the highest directory on the way that isn't staged to be unknown instead.
        }
        Problem(relative, problem);
    }

    /// <summary>Records the whole source as unknown, with a warning.</summary>
    private void Unavailable(string warning, SourceProblem problem)
    {
        Problem(HomePath.Root, problem);
        Warn(warning);
    }

    private void Problem(string relative, SourceProblem problem) => _problems[relative] = problem;

    private void Skip(string relative, string reason) =>
        Warn($"skipping {Out.Field(relative.Length == 0 ? Source : relative)} from {Source}: {reason}");

    /// <summary>Stops staging, keeping what's staged so far; what's left is unknown.</summary>
    private void Stop(string reason)
    {
        _stopped = true;
        var advice = _layer == HomeLayer.Seed ? "link less into it" : "select less in [home].inherit";
        Warn($"staged only part of {Subject}: {reason}; {advice}");
    }

    private void Warn(string message)
    {
        _warningCount++;
        if (_warnings.Count < MaxWarnings)
            _warnings.Add(message);
    }

    /// <summary>A directory or the target on a resolved path.</summary>
    /// <param name="Name">Its name.</param>
    /// <param name="Status">What it is.</param>
    private sealed record Step(string Name, FileStatus Status);

    /// <summary>A resolved path.</summary>
    /// <param name="Path">The real path, with no symlink in it.</param>
    /// <param name="Status">What's there.</param>
    /// <param name="Chain">Each directory from / down, ending with what's there.</param>
    /// <param name="FollowedLink">Whether any symlink was followed to get there.</param>
    private sealed record Resolution(
        string Path,
        FileStatus Status,
        IReadOnlyList<Step> Chain,
        bool FollowedLink);

    /// <summary>Why a path wasn't resolved.</summary>
    /// <param name="Reason">Why, for a warning.</param>
    /// <param name="Problem">What it makes the path in the layer: a broken or refused link, or unreadable.</param>
    /// <param name="Missing">
    /// Whether nothing is there, or a file is on the way, at a component of the path as given, once every symlink
    /// before it led to a directory, so the path is absent. Never where a symlink's target names what's missing.
    /// </param>
    private sealed record Refusal(string Reason, SourceProblem Problem, bool Missing);
}

/// <summary>How much of a source of a sandbox home is staged at most.</summary>
/// <param name="MaxBytes">The most bytes of files.</param>
/// <param name="MaxEntries">The most files and directories, each counted once it's past the exclusions.</param>
internal sealed record SeedLimits(long MaxBytes, int MaxEntries)
{
    /// <summary>Gets the limits sessions use: 256 MB and 20,000 entries, so no big linked tree stalls one.</summary>
    public static SeedLimits Default { get; } = new(256L * 1024 * 1024, 20_000);
}

/// <summary>What staging a source of a sandbox home did (<see cref="SeedStaging"/>).</summary>
internal sealed record SeedStagingResult
{
    /// <summary>Gets which layer was staged.</summary>
    public required HomeLayer Layer { get; init; }

    /// <summary>Gets the directory it was staged in, laid out like a home.</summary>
    public required string Directory { get; init; }

    /// <summary>Gets each path that couldn't be staged in full, and why, for <see cref="StagedLayer.Read"/>.</summary>
    public required IReadOnlyDictionary<string, SourceProblem> Problems { get; init; }

    /// <summary>Gets the warnings to show, the last one counting any more there were.</summary>
    public required IReadOnlyList<string> Warnings { get; init; }

    /// <summary>Gets how many files were staged.</summary>
    public int Files { get; init; }

    /// <summary>Gets how many bytes they hold.</summary>
    public long Bytes { get; init; }

    /// <summary>
    /// Gets whether to caution that files inherited from the user's home can hold secrets beyond those Pen excludes:
    /// set whenever user config selects any.
    /// </summary>
    public bool SecretsCaution { get; init; }

    /// <summary>Reads the staged layer, each path in <see cref="Problems"/> unknown in it.</summary>
    public StagedLayer ReadLayer() => StagedLayer.Read(Layer, Directory, Problems);
}
