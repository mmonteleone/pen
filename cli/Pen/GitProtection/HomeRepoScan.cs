using Pen.Platform;
using Pen.Shared.Git;

namespace Pen.GitProtection;

/// <summary>
/// Looks for Git repos in a sandbox home where the user is likely to go on the host: a tripwire, not a protection.
/// </summary>
/// <remarks>
/// <para>
/// The agent writes the whole home, which is a host dir, and can make a repo anywhere in it at any time. Host Git
/// would then load that repo's config, core.fsmonitor included, if a Git-aware prompt or an IDE runs there. Pen can't
/// prevent that in a tree the host can see, so the docs carry the rule and this only warns. It doesn't move anything
/// aside, since other sessions may be using the home.
/// </para>
/// <para>
/// It looks at the home's own entries, and at <see cref="ScannedDirs"/> and what's in them to <see cref="MaxDepth"/>
/// levels down: for a .git of any type, and for a directory with a bare repo's layout as <see cref="RepoScan"/>
/// recognizes it. Legitimate cache repos (go/pkg/mod, .cargo/git) are outside those dirs. A .git's contents aren't
/// entered.
/// </para>
/// <para>
/// It only reads names and file types, and never runs Git or writes to disk. It doesn't follow a symlink in the
/// home: a scanned dir, and each directory on the way to it, must be a real directory by lstat, and only entries the
/// listing reports as real directories are entered. Each directory is lstat'ed before and after it's listed, and a
/// listing is used only if the directory's identity didn't change between the two, so one swapped for a symlink by a
/// session still running is reported rather than read through. A directory above it swapped that way could still
/// be read through, which at worst lists names from elsewhere. It reads at most <see cref="MaxEntries"/> entries in
/// all, and says so when it stops there.
/// </para>
/// </remarks>
internal static class HomeRepoScan
{
    /// <summary>The dirs below the home that are scanned, with their contents, relative to the home.</summary>
    internal static readonly IReadOnlyList<string> ScannedDirs =
        [".claude", ".codex", ".config", ".local/share/opencode", ".pi"];

    /// <summary>How many levels below each scanned dir are listed: 3 lists .claude/a/b/c, not c/d.</summary>
    internal const int MaxDepth = 3;

    /// <summary>How many entries the scan reads before it stops, so a huge tree can't hold up the end.</summary>
    internal const int MaxEntries = 50_000;

    /// <summary>Scans the sandbox home <paramref name="home"/>.</summary>
    /// <param name="home">The home's host path, absolute. Nothing is found when it's missing or not a real dir.</param>
    /// <returns>What it found, each list in ordinal order.</returns>
    public static HomeScan Scan(string home) => Scan(home, MaxEntries);

    /// <summary>Scans <paramref name="home"/>, stopping after <paramref name="maxEntries"/> entries.</summary>
    internal static HomeScan Scan(string home, int maxEntries) => new Walk(maxEntries).Run(home);

    /// <summary>Scans <paramref name="home"/> and writes the warnings about what it finds, if anything.</summary>
    /// <remarks>A scan that fails only warns: the scan is only a tripwire.</remarks>
    public static void Warn(string home)
    {
        IReadOnlyList<MessageParts> warnings;
        try
        {
            warnings = FormatWarnings(home, Scan(home));
        }
        catch (Exception error)
        {
            warnings = [new($"the sandbox home's repo check couldn't finish: {Out.Describe(error)}", [])];
        }
        foreach (var warning in warnings)
            Out.Warning(warning);
    }

    /// <summary>Words the warnings about what <paramref name="scan"/> found in <paramref name="home"/>.</summary>
    /// <returns>The warnings, or none when there's nothing to warn about.</returns>
    /// <remarks>
    /// Each path is shown relative to the home, which is ~ in the sandbox. The paths hold names the agent chose, so
    /// each goes through <see cref="Out.Field"/>.
    /// </remarks>
    internal static IReadOnlyList<MessageParts> FormatWarnings(string home, HomeScan scan)
    {
        List<MessageParts> warnings = [];
        if (scan.Repos.Count > 0)
        {
            warnings.Add(new($"the sandbox home {Out.Field(home)} has Git repos the agent may have made:",
                [
                    .. scan.Repos.Select(repo => PathChecks.FormatPath(home, repo)),
                    "Host git, a Git-aware shell prompt or an IDE there would run code the agent chose: don't use " +
                        "them in the sandbox home.",
                ],
                "Remove them from inside a session, or reset the home with pen clean."));
        }
        if (scan.Unchecked.Count > 0)
        {
            warnings.Add(new("the sandbox home's repo check couldn't look in these, so a repo there would be missed:",
                [.. scan.Unchecked.Select(dir => PathChecks.FormatPath(home, dir))]));
        }
        if (scan.Capped)
        {
            warnings.Add(new($"the sandbox home's repo check stopped after {MaxEntries} entries, so it may have " +
                "missed some", []));
        }
        return warnings;
    }

    /// <summary>One scan of a home.</summary>
    private sealed class Walk(int maxEntries)
    {
        private readonly List<string> _repos = [];
        private readonly List<string> _unchecked = [];
        private readonly Stack<(string Dir, int Depth)> _pending = new();
        private int _entries;
        private bool _capped;

        /// <summary>Scans the home's own entries, then each scanned dir that's a real directory.</summary>
        public HomeScan Run(string home)
        {
            if (!Native.CanStat)
            {
                // Without lstat nothing can be listed without following links.
                _unchecked.Add(home);
                return Result();
            }
            if (!Path.IsPathFullyQualified(home) || !IsRealDirectory(home))
                return Result();
            // The home's own entries, for ~/.git and a bare layout at the home itself; nothing below it is queued.
            ScanDirectory(home, enter: false, childDepth: 0);
            foreach (var relative in ScannedDirs)
            {
                if (FindRealDirectory(home, relative) is { } dir)
                    _pending.Push((dir, 0));
            }
            while (!_capped && _pending.TryPop(out var next))
                ScanDirectory(next.Dir, enter: next.Depth < MaxDepth, childDepth: next.Depth + 1);
            return Result();
        }

        private HomeScan Result() =>
            new([.. _repos.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                [.. _unchecked.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)], _capped);

        /// <summary>
        /// Notes a .git among <paramref name="dir"/>'s entries and a bare layout in it, and with
        /// <paramref name="enter"/> queues its real directories at <paramref name="childDepth"/>.
        /// </summary>
        /// <remarks>
        /// It reads one entry more than the cap leaves, so a listing that goes past the cap is known to; what it read
        /// up to the cap is still looked at.
        /// </remarks>
        private void ScanDirectory(string dir, bool enter, int childDepth)
        {
            var status = Native.Stat(dir, follow: false);
            if (status is not { IsDirectory: true } before)
            {
                // Gone since it was queued is nothing to check; anything else there now is what a race would make.
                if (status is not null || !Native.IsMissing(dir))
                    _unchecked.Add(dir);
                return;
            }
            var left = maxEntries - _entries;
            var listed = DirectoryListing.ReadOrNull(dir, left + 1);
            if (listed is null || Native.Stat(dir, follow: false) is not { IsDirectory: true } after
                || (after.Device, after.Inode) != (before.Device, before.Inode))
            {
                _unchecked.Add(dir);
                return;
            }
            var entries = listed;
            if (listed.Count > left)
            {
                _capped = true;
                entries = [.. listed.Take(left)];
            }
            _entries += entries.Count;
            foreach (var entry in entries)
            {
                var path = Path.Join(dir, entry.Name);
                // Every spelling Git refuses to check out as .git, as RepoScan matches them: a file system that
                // folds case finds .GIT for .git.
                if (DotGit.IsDotGit(entry.Name))
                    _repos.Add(path);
                else if (enter && entry.IsDirectory && !entry.IsLink)
                    _pending.Push((path, childDepth));
            }
            if (RepoScan.HasGitDirLayout(entries))
                _repos.Add(dir);
        }

        /// <summary>
        /// Finds <paramref name="relative"/> below <paramref name="home"/> if it and each directory on the way are
        /// real directories.
        /// </summary>
        /// <returns>Its path, or null when one of them is missing, a symlink or not a directory.</returns>
        private static string? FindRealDirectory(string home, string relative)
        {
            var dir = home;
            foreach (var part in relative.Split('/'))
            {
                dir = Path.Join(dir, part);
                if (!IsRealDirectory(dir))
                    return null;
            }
            return dir;
        }

        /// <summary>Whether lstat finds a directory at <paramref name="path"/>, not a symlink to one.</summary>
        private static bool IsRealDirectory(string path) => Native.Stat(path, follow: false) is { IsDirectory: true };
    }
}

/// <summary>What a scan of a sandbox home found (<see cref="HomeRepoScan"/>).</summary>
/// <param name="Repos">
/// Each .git (of any type) and each directory with a bare repo's layout, by its host path, in ordinal order.
/// </param>
/// <param name="Unchecked">
/// The directories it couldn't list, or that changed while it listed them, so a repo there would be missed.
/// </param>
/// <param name="Capped">Whether it stopped at its cap on entries before seeing everything.</param>
internal sealed record HomeScan(IReadOnlyList<string> Repos, IReadOnlyList<string> Unchecked, bool Capped)
{
    /// <summary>Gets whether there's nothing to warn about.</summary>
    public bool IsClean => Repos.Count == 0 && Unchecked.Count == 0 && !Capped;
}
