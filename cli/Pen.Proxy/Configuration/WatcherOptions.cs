using System.ComponentModel.DataAnnotations;

namespace Pen.Proxy.Configuration;

/// <summary>The working tree the watcher keeps free of planted repositories, and its limits.</summary>
/// <remarks><c>ProxyOptionsLoader</c> checks what an attribute can't: the paths, and the time span.</remarks>
internal sealed class WatcherOptions
{
    /// <summary>The shortest <see cref="RewatchInterval"/> allowed.</summary>
    public static readonly TimeSpan MinRewatchInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>The longest <see cref="RewatchInterval"/> allowed.</summary>
    public static readonly TimeSpan MaxRewatchInterval = TimeSpan.FromMinutes(1);

    /// <summary>The shortest <see cref="MaxLag"/> allowed.</summary>
    public static readonly TimeSpan MinMaxLag = TimeSpan.FromMilliseconds(100);

    /// <summary>The longest <see cref="MaxLag"/> allowed.</summary>
    public static readonly TimeSpan MaxMaxLag = TimeSpan.FromMinutes(1);

    /// <summary>The longest <see cref="GitFilePatience"/> allowed.</summary>
    public static readonly TimeSpan MaxGitFilePatience = TimeSpan.FromSeconds(10);

    /// <summary>The default <see cref="CanaryDirectory"/>: the tmpfs only the proxy container sees.</summary>
    public const string DefaultCanaryDirectory = "/run/pen-proxy";

    /// <summary>Gets or sets the working tree to watch, an absolute path with no symlink in it as the proxy container
    /// sees it; the watcher runs only with it set.</summary>
    public string? Tree { get; set; }

    /// <summary>Gets or sets the git dir of the repository the tree belongs to (a linked worktree's common dir), an
    /// absolute path, or null when the tree isn't in a repository.</summary>
    /// <remarks>Nothing in it, or it, is moved; and a <c>.git</c> file pointing at a directory under its
    /// <c>modules/</c> or <c>worktrees/</c>, as host Git's <c>git submodule add</c> and <c>git worktree add</c> make,
    /// is kept.</remarks>
    public string? GitDir { get; set; }

    /// <summary>Gets or sets the <c>.git</c> entries the session started with that stay where they are: paths
    /// relative to <see cref="Tree"/>, with '/' between names, each ending in a spelling of <c>.git</c>, and each the
    /// root of a pinned git filter export, which <c>ProxyOptionsLoader</c> checks.</summary>
    /// <remarks>An entry stays only while it's the directory pen-mount mounted the filter over
    /// (<c>PinnedRoots</c>, by device and inode): one whose export start.sh didn't mount, or that the host replaced
    /// since, is moved aside like any other <c>.git</c>.</remarks>
    public IReadOnlyList<string> Kept { get; set; } = [];

    /// <summary>Gets or sets the linked worktrees' <c>.git</c> files the session started with that stay where they
    /// are while each holds exactly what it held then: <c>ProxyOptionsLoader</c> checks each path as it does
    /// <see cref="Kept"/>'s, one per directory, and its content.</summary>
    /// <remarks>Each is kept by its content, never by where it points, and one that changes, by whichever spelling of
    /// its name, is moved aside like any other <c>.git</c>.</remarks>
    public IReadOnlyList<KeptGitFile> KeptFiles { get; set; } = [];

    /// <summary>Gets or sets the common dirs outside <see cref="Tree"/> that the git filter serves as pinned exports,
    /// where a linked worktree host Git adds to the tree while the session runs may have its entry, which
    /// <c>ProxyOptionsLoader</c> checks.</summary>
    /// <remarks>A <c>.git</c> file leading to an entry directly in one's <c>worktrees/</c>, by its path or through a
    /// symlink in one of <see cref="LinkDirs"/>, is kept while that entry's <c>commondir</c> is <c>../..</c> and its
    /// <c>gitdir</c> leads back to the file, and the common dir is the one pen-mount mounted the filter over: the git
    /// filter refuses the agent a new entry there and any change to those two files.</remarks>
    public IReadOnlyList<string> CommonDirs { get; set; } = [];

    /// <summary>Gets or sets the directories outside <see cref="Tree"/>, bound read-only in the proxy's container from
    /// the host's, whose symlinks a <c>.git</c> file may lead to an entry in one of <see cref="CommonDirs"/> through:
    /// absolute paths, which <c>ProxyOptionsLoader</c> checks.</summary>
    /// <remarks>The agent's container has the session's read-only copy of each, so only the host makes one there.
    /// </remarks>
    public IReadOnlyList<string> LinkDirs { get; set; } = [];

    /// <summary>Gets or sets how many changes wait to be read before more are dropped; dropping any makes the watcher
    /// scan the whole tree.</summary>
    /// <remarks>Each change has room for 32 bytes of names; the queue grows to that as it fills.</remarks>
    [Range(1024, 1_000_000)]
    public int MaxPendingNotices { get; set; } = 65536;

    /// <summary>Gets or sets how long the watcher waits after starting to watch the tree before it may start again,
    /// which it does when watching failed or couldn't start; and how often it scans the whole tree while part of it
    /// can't be watched (past the user's limit on watches).</summary>
    /// <remarks>From <see cref="MinRewatchInterval"/> to <see cref="MaxRewatchInterval"/>, which
    /// <c>ProxyOptionsLoader</c> checks. Each start is followed by a scan of the whole tree.</remarks>
    public TimeSpan RewatchInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets or sets how long a <c>.git</c> file may point under <see cref="GitDir"/>'s <c>modules/</c> or
    /// <c>worktrees/</c> at a directory that isn't there before it's moved aside: host Git's <c>git submodule add</c>
    /// writes the file before it makes the directory. Git refuses such a file meanwhile.</summary>
    /// <remarks>From zero to <see cref="MaxGitFilePatience"/>, which <c>ProxyOptionsLoader</c> checks.</remarks>
    public TimeSpan GitFilePatience { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets or sets how far behind the watcher may fall before it reports itself not ready: how long the
    /// oldest notification may wait to be handled, and how long past its time a look again on the clock may run.
    /// </summary>
    /// <remarks>From <see cref="MinMaxLag"/> to <see cref="MaxMaxLag"/>, which <c>ProxyOptionsLoader</c> checks. It
    /// reports itself ready again once it has caught up. Pen pauses the agent while the watcher isn't ready.</remarks>
    public TimeSpan MaxLag { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets or sets where each watch of the tree makes the directory of its own its canary goes through, to
    /// measure how long notifications take to come through: an absolute path outside <see cref="Tree"/>, which
    /// <c>ProxyOptionsLoader</c> checks, made if it isn't there.</summary>
    /// <remarks>Only pen-proxy may write there: anyone else could make a canary come back early.</remarks>
    public string CanaryDirectory { get; set; } = DefaultCanaryDirectory;
}

/// <summary>A linked worktree's <c>.git</c> file the session started with, kept while it holds just what it held then.
/// </summary>
internal sealed class KeptGitFile
{
    /// <summary>Gets or sets its path relative to <see cref="WatcherOptions.Tree"/>, ending in <c>.git</c>.</summary>
    public string? Path { get; set; }

    /// <summary>Gets or sets what it held: UTF-8 text with no NUL, at most <c>TreeRules.MaxGitFileBytes</c> bytes.
    /// </summary>
    public string? Content { get; set; }
}
