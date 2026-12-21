namespace Pen.Homes;

/// <summary>The home-relative paths no sandbox home inherits from the user's home, whatever selects them: logins,
/// keys and other credentials, Docker's state, every <c>.git</c>, and Pen's own config, state and caches.</summary>
/// <remarks>
/// <para>
/// A path that is one of them or inside one is excluded; a broader path that only holds one, such as
/// <c>.config/</c>, isn't, and only what's excluded below it is left out. Paths are compared by component, ignoring
/// case (<see cref="HomeSelection.FoldCase"/>), since a home on a file system that folds names reaches
/// <c>.ssh</c> as <c>.SSH</c> too. That's only the check by name: aliases a file system makes otherwise (another
/// Unicode form, a hard link, a symlink) are for the check of what a path resolves to.
/// </para>
/// <para>
/// Pen's own paths are where <see cref="Platform.HostEnv"/> puts them, relative to the home: its config dir, state
/// root (every repo's sandbox home among them) and cache root.
/// </para>
/// </remarks>
internal static class HomeExclusions
{
    /// <summary>What excludes a <c>.git</c> component at any depth, in any case.</summary>
    public static HomeExclusion GitEntry { get; } =
        new(".git", IsDirectory: false, "is a repo's, and its config can hold tokens");

    /// <summary>Gets the excluded paths, each with everything inside it, apart from <see cref="GitEntry"/>.</summary>
    public static IReadOnlyList<HomeExclusion> All { get; } =
    [
        new(".docker", IsDirectory: true, "holds Docker's logins and state"),
        new(".claude/.credentials.json", IsDirectory: false, "holds Claude Code's login"),
        new(".codex/auth.json", IsDirectory: false, "holds Codex's login"),
        new(".local/share/opencode/auth.json", IsDirectory: false, "holds OpenCode's login"),
        new(".pi/agent/auth.json", IsDirectory: false, "holds Pi's login"),
        new(".config/gh", IsDirectory: true, "holds the GitHub CLI's login"),
        new(".ssh", IsDirectory: true, "holds SSH keys"),
        new(".gnupg", IsDirectory: true, "holds GnuPG keys"),
        new(".aws", IsDirectory: true, "holds AWS credentials"),
        new(".netrc", IsDirectory: false, "holds passwords"),
        new(".config/pen", IsDirectory: true, "is Pen's own config, which holds your tokens"),
        new(".local/state/pen", IsDirectory: true, "is Pen's own state, which holds every repo's sandbox home"),
        new(".cache/pen", IsDirectory: true, "is Pen's own cache, which every sandbox writes"),
    ];

    /// <summary>Finds what excludes <paramref name="path"/>: it has a <c>.git</c> component, or it is one of
    /// <see cref="All"/> or inside one.</summary>
    /// <param name="path">A home-relative path (<see cref="HomePath.IsValid"/>).</param>
    /// <returns>What excludes it, or null where nothing does.</returns>
    public static HomeExclusion? Find(string path)
    {
        if (path.Split('/').Any(component => HomeSelection.FoldCase(component) == GitEntry.Path))
            return GitEntry;
        return All.FirstOrDefault(excluded => HomeSelection.IsSameOrInside(path, excluded.Path));
    }
}

/// <summary>A path no sandbox home inherits (<see cref="HomeExclusions"/>).</summary>
/// <param name="Path">The home-relative path, in lower case.</param>
/// <param name="IsDirectory">Whether it's a directory, for showing it.</param>
/// <param name="Reason">Why it's excluded, as the rest of a sentence that starts with <see cref="Shown"/>.</param>
internal sealed record HomeExclusion(string Path, bool IsDirectory, string Reason)
{
    /// <summary>Gets the path as messages show it, a directory's with a trailing <c>/</c>.</summary>
    public string Shown => IsDirectory ? Path + "/" : Path;
}
