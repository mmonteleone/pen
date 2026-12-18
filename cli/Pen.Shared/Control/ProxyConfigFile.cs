using Pen.Shared.Egress;

namespace Pen.Shared.Control;

/// <summary>The proxy.json pen writes for a session's pen-proxy: the settings it binds its options from.</summary>
/// <remarks>
/// <para>pen keeps it current, rewriting the policy whenever it changes one, so a restarted pen-proxy starts from the
/// policy last applied. Serialized by <see cref="ProxyConfigJson"/>, with the names pen-proxy's options use.</para>
/// <para>Each setting pen leaves out keeps pen-proxy's default.</para>
/// </remarks>
/// <param name="Features">The features to run (<see cref="ForSession"/>).</param>
/// <param name="Egress">Where the egress proxy listens.</param>
/// <param name="Events">Where the event log writes; null (left out) for none.</param>
/// <param name="Policy">The egress policy to start with.</param>
/// <param name="Watcher">The working tree the watcher keeps free of planted repos, or null when it doesn't run.</param>
/// <param name="GitFilter">What the git filter serves, or null when it doesn't run.</param>
/// <param name="Protect">What start.sh protects in the agent's mount namespace, or null (left out) for nothing.</param>
internal sealed record ProxyConfigFile(
    IReadOnlyList<string> Features,
    ProxyConfigFile.EgressSettings Egress,
    ProxyConfigFile.EventSettings? Events,
    ProxyConfigFile.PolicySettings Policy,
    ProxyConfigFile.WatcherSettings? Watcher = null,
    ProxyConfigFile.GitFilterSettings? GitFilter = null,
    ProxyConfigFile.ProtectSettings? Protect = null)
{
    /// <summary>The control channel's feature name.</summary>
    public const string ControlFeature = "control";

    /// <summary>The egress proxy's feature name.</summary>
    public const string EgressFeature = "egress";

    /// <summary>The working-tree watcher's feature name.</summary>
    public const string WatcherFeature = "watcher";

    /// <summary>The git filter's feature name.</summary>
    public const string GitFilterFeature = "git-filter";

    /// <summary>The most exports pen asks a session's git filter to serve: each holds up to
    /// <c>GitFilter:MaxOpenFiles</c> and <c>GitFilter:MaxKeptDescriptors</c> descriptors (4,608 by default), and this
    /// many fit, with everything else pen-proxy holds, under a 512Ki descriptor limit.</summary>
    public const int MaxExports = 100;

    /// <summary>The kind of export served with the git dir rules.</summary>
    public const string GitDirKind = "GitDir";

    /// <summary>The kind of export served with the working-tree rule (a submodule's checkout), where nothing may be
    /// named .git.</summary>
    public const string WorkingTreeKind = "WorkingTree";

    /// <summary>The kind of protected path that's a directory bound over itself, read-write, so the agent can't rename
    /// it away and put something else at a protected path below it.</summary>
    public const string SelfBindKind = "SelfBind";

    /// <summary>The kind of protected path that's a file or directory bound over itself read-only.</summary>
    public const string ReadOnlyKind = "ReadOnly";

    /// <summary>The most paths pen asks start.sh to protect: no more than the mounts a session's hide, [replace] and
    /// protect may need together.</summary>
    public const int MaxProtectedPaths = 1000;

    /// <summary>The longest protected path, in UTF-16 code units: Linux's <c>PATH_MAX</c>, which no path pen-mount can
    /// open exceeds in bytes, so none it can protect does in code units.</summary>
    public const int MaxProtectedPathLength = 4096;

    /// <summary>The listen address that means the container's internal network: its one interface with no gateway.
    /// </summary>
    /// <remarks>A session's proxy container is on two networks: the internal one it shares with the agent, which has
    /// no route out, and the one it reaches the internet through. Docker gives it a gateway only on the second.
    /// </remarks>
    public const string InternalNetwork = "internal";

    /// <summary>Makes a session's proxy.json: the control channel, the egress proxy and the watcher, with the git
    /// filter when it serves anything.</summary>
    /// <param name="eventsDirectory">The event log's directory, as pen-proxy's container sees it.</param>
    /// <param name="policy">The egress policy.</param>
    /// <param name="revision">The policy's revision.</param>
    /// <param name="watcher">The working tree the watcher keeps free of planted repos.</param>
    /// <param name="gitFilter">What the git filter serves, or null when it doesn't run.</param>
    /// <param name="protect">What start.sh protects in the agent's mount namespace, or null for nothing.</param>
    public static ProxyConfigFile ForSession(
        string eventsDirectory,
        EgressPolicy policy,
        long revision,
        WatcherSettings watcher,
        GitFilterSettings? gitFilter,
        ProtectSettings? protect = null)
    {
        IReadOnlyList<string> features = gitFilter is null
            ? [ControlFeature, EgressFeature, WatcherFeature]
            : [ControlFeature, EgressFeature, WatcherFeature, GitFilterFeature];
        return new(features, new(InternalNetwork), new(eventsDirectory), PolicySettings.From(policy, revision), watcher,
            gitFilter, protect);
    }

    /// <summary>Makes the proxy.json of a docker session's proxy-dind: the control channel and the git filter alone,
    /// serving what the session's proxy serves, with no event log and no policy, as it runs no egress proxy.</summary>
    /// <param name="gitFilter">What the git filter serves: the session's proxy's exports, with the common dirs outside
    /// the project read-only.</param>
    public static ProxyConfigFile ForDind(GitFilterSettings gitFilter) =>
        new([ControlFeature, GitFilterFeature], new(InternalNetwork), Events: null, new(0, [], false, [], []),
            GitFilter: gitFilter);

    /// <summary>Where the egress proxy listens.</summary>
    /// <param name="ListenAddress">An IP address, or <see cref="InternalNetwork"/>.</param>
    internal sealed record EgressSettings(string ListenAddress);

    /// <summary>Where the event log writes.</summary>
    /// <param name="Directory">The directory, an absolute path in pen-proxy's container.</param>
    internal sealed record EventSettings(string Directory);

    /// <summary>The working tree the watcher keeps free of planted repos.</summary>
    /// <param name="Tree">The tree, an absolute path with no symlink in it, the same in pen-proxy's container.</param>
    /// <param name="GitDir">The git dir of the repo the tree belongs to (a linked worktree's common dir), which the
    /// watcher leaves alone along with the <c>.git</c> files pointing into its <c>modules/</c> and
    /// <c>worktrees/</c>; or null outside a repo.</param>
    /// <param name="Kept">The <c>.git</c> entries the session started with that stay, relative to
    /// <paramref name="Tree"/>: each is the root of a pinned git filter export, and stays only while it's the directory
    /// pen-mount mounted the filter over.</param>
    /// <param name="KeptFiles">The linked worktrees' <c>.git</c> files the session started with that stay while each
    /// holds just what it held then, relative to <paramref name="Tree"/>; null (left out) when there are none.</param>
    /// <param name="CommonDirs">The common dirs outside the tree the git filter serves, absolute paths the same in
    /// pen-proxy's container, where a linked worktree host Git adds to the tree while the session runs may have its
    /// entry: its <c>.git</c> file is kept while its entry's <c>gitdir</c> leads back to it; null (left out) for none.
    /// </param>
    /// <param name="LinkDirs">The directories outside the tree, bound read-only at the same paths in pen-proxy's
    /// container, whose symlinks such a <c>.git</c> file may lead to its entry through; null (left out) for none.
    /// </param>
    internal sealed record WatcherSettings(
        string Tree,
        string? GitDir,
        IReadOnlyList<string> Kept,
        IReadOnlyList<KeptFileSettings>? KeptFiles = null,
        IReadOnlyList<string>? CommonDirs = null,
        IReadOnlyList<string>? LinkDirs = null);

    /// <summary>A linked worktree's <c>.git</c> file the watcher keeps while it holds just what it held at the start.
    /// </summary>
    /// <param name="Path">Its path relative to the watcher's tree.</param>
    /// <param name="Content">What it held: UTF-8 text with no NUL.</param>
    internal sealed record KeptFileSettings(string Path, string Content);

    /// <summary>What the git filter serves.</summary>
    /// <param name="Exports">The directories it serves, each mounted at the same path in the agent's container, in
    /// the order start.sh mounts them.</param>
    /// <param name="RequireBirthTime">False where a pinned export's root may be pinned by its device and inode alone,
    /// when the file system its container sees records no birth time: Docker in a VM sharing a macOS file system, which
    /// never gives a new directory a removed one's inode number. Null (left out) otherwise: one without a birth time
    /// is refused.</param>
    internal sealed record GitFilterSettings(IReadOnlyList<ExportSettings> Exports, bool? RequireBirthTime = null);

    /// <summary>A directory the git filter serves.</summary>
    /// <param name="Root">The directory, an absolute path in normal form with no control character, the same in both
    /// containers, and neither inside another export nor holding one.</param>
    /// <param name="Kind">Which rules it's served with: <see cref="GitDirKind"/> or <see cref="WorkingTreeKind"/>.
    /// </param>
    /// <param name="Pinned">True for a nested clone's <c>.git</c>: served only while it's the directory the session
    /// started with, never mounted again over another; null (left out) otherwise.</param>
    /// <param name="Worktrees">For a git dir, the names of the entries in its <c>worktrees/</c> that may change, by
    /// the entry rules: the session's own linked worktrees'. Null (left out) for none.</param>
    /// <param name="MainWorktree">False where the git dir is a linked worktree's common dir served without its main
    /// worktree, whose own state is then read-only; null (left out) otherwise.</param>
    /// <param name="ReadOnly">True where the filter is mounted read-only over the export: a linked worktree's common
    /// dir outside the project, as proxy-dind serves it; null (left out) otherwise.</param>
    internal sealed record ExportSettings(
        string Root,
        string Kind = GitDirKind,
        bool? Pinned = null,
        IReadOnlyList<string>? Worktrees = null,
        bool? MainWorktree = null,
        bool? ReadOnly = null);

    /// <summary>What start.sh protects in the agent's mount namespace, with pen-mount, before it mounts the git
    /// filter: none of it in dind.</summary>
    /// <param name="Paths">The paths, in the order they're made: a directory before anything in it.</param>
    internal sealed record ProtectSettings(IReadOnlyList<ProtectedPathSettings> Paths);

    /// <summary>A path start.sh protects.</summary>
    /// <param name="Path">The path, an absolute path in normal form with no control character, inside the watcher's
    /// tree, the same in both containers.</param>
    /// <param name="Kind"><see cref="SelfBindKind"/> for a directory bound over itself read-write, recursively, or
    /// <see cref="ReadOnlyKind"/> for a file or directory bound over itself read-only.</param>
    internal sealed record ProtectedPathSettings(string Path, string Kind);

    /// <summary>An egress policy and its revision.</summary>
    /// <param name="Revision">The revision: each policy pen sets has a higher one.</param>
    /// <param name="NamedAllow">The domains allowed by name.</param>
    /// <param name="Open">Whether open egress is on.</param>
    /// <param name="Deny">The denied domains.</param>
    /// <param name="ToolDomains">The tools' domains merged into the allow list.</param>
    internal sealed record PolicySettings(
        long Revision,
        IReadOnlyList<string> NamedAllow,
        bool Open,
        IReadOnlyList<string> Deny,
        IReadOnlyList<string> ToolDomains)
    {
        /// <summary>Describes <paramref name="policy"/> as <paramref name="revision"/>.</summary>
        public static PolicySettings From(EgressPolicy policy, long revision) =>
            new(revision, policy.NamedAllow, policy.IsOpen, policy.Deny, policy.ToolDomains);

        /// <summary>Makes the policy this describes.</summary>
        /// <exception cref="ArgumentException">An entry of <see cref="NamedAllow"/> or <see cref="Deny"/> isn't a
        /// lowercase domain or .domain wildcard, or a list holds a null.</exception>
        public EgressPolicy ToPolicy()
        {
            var data = new PolicyData(NamedAllow, Open, Deny, ToolDomains);
            if (data.FindInvalidEntry() is { } invalid)
                throw new ArgumentException($"'{invalid}' isn't a lowercase domain or .domain wildcard");
            return data.ToPolicy();
        }
    }
}
