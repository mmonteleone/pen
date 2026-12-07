using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Pen.Configuration;
using Pen.Platform;
using Pen.Projects;
using Pen.Shared.Egress;
using Pen.Tools;

namespace Pen.Trust;

/// <summary>The approvals of what .pen/ asks for, for one directory.</summary>
/// <remarks>
/// <para>
/// They're in &lt;runtime dir&gt;/trust-&lt;hash(dir)&gt;: out of the sandbox's reach, and per directory, so a
/// worktree the agent made starts with none of its own. <see cref="TrustGate"/> may copy in what one other directory
/// of the repo approved, when .pen/ asks for exactly that (<see cref="LoadOthers"/>): an agent can make a worktree's
/// .pen/ identical to settings approved elsewhere, but that grants nothing not already approved together. A store is
/// immutable; approving returns the store as written. Writes to a directory's file take turns by a lock beside it, so a
/// concurrent write isn't lost to one that read the file earlier (<see cref="TryApprove"/>).
/// </para>
/// <para>
/// The file is plain text, a line for each approval. Every value is checked to be a strict shape, when written and
/// when read, so none can hold a line break and add an approval. Anything else in the file means it's corrupt, and a
/// corrupt store approves nothing. The file names its directory because hash(dir) is short enough to collide on
/// purpose.
/// </para>
/// </remarks>
internal sealed class TrustStore
{
    private const string Header = "pen-trust 1";

    /// <summary>How many times a write tries for the directory's lock, <see cref="LockPoll"/> apart: 10 s.</summary>
    private const int LockTries = 500;

    private static readonly TimeSpan LockPoll = TimeSpan.FromMilliseconds(20);

    private readonly string _path;
    private readonly HashSet<string> _domains = new(StringComparer.Ordinal);

    /// <summary><see cref="_domains"/> to match against, made when first needed after the last change.</summary>
    private DomainSet? _domainSet;

    /// <summary>Whether allow = ["*"] is approved.</summary>
    /// <remarks>
    /// Kept apart from <see cref="_domains"/>, so it covers only the project's own "*" entry: a domain allowed by
    /// name reaches private addresses, which open egress doesn't.
    /// </remarks>
    private bool _anyDomain;
    private readonly HashSet<string> _owners = new(StringComparer.Ordinal);
    private readonly HashSet<string> _tools = new(StringComparer.Ordinal);

    /// <summary>The domains approved for a tool, as "name:version domain".</summary>
    /// <remarks>Kept apart from <see cref="_domains"/>, so neither approves for the other.</remarks>
    private readonly HashSet<string> _toolDomains = new(StringComparer.Ordinal);

    /// <summary>Whether docker = true is approved.</summary>
    public bool Docker { get; private set; }

    /// <summary>The approved hash of .pen/ (see <see cref="PenDirHash"/>), or null.</summary>
    public string? LayerHash { get; private set; }

    /// <summary>The directory whose approvals these are, as its file names it.</summary>
    public string Dir { get; }

    private TrustStore(string path, string dir)
    {
        _path = path;
        Dir = dir;
    }

    /// <summary>Gets the path of the store for <paramref name="dir"/> in <paramref name="runtimeDir"/>.</summary>
    public static string GetPath(string runtimeDir, string dir) =>
        Path.Combine(runtimeDir, $"trust-{Project.HashPath(dir)}");

    /// <summary>Loads the approvals for <paramref name="project"/>'s directory.</summary>
    /// <returns>The store; with no approvals if its file is missing, unreadable or corrupt.</returns>
    public static TrustStore For(HostEnv host, Project project) => Load(host.GetRuntimeDir(project.Key), project.Dir);

    /// <summary>Loads the approvals for <paramref name="dir"/> from <paramref name="runtimeDir"/>.</summary>
    /// <returns>The store; with no approvals if its file is missing, unreadable or corrupt.</returns>
    /// <remarks>Doesn't throw for any of those.</remarks>
    public static TrustStore Load(string runtimeDir, string dir) => Read(GetPath(runtimeDir, dir), dir);

    /// <summary>Loads the approvals of the repo's other directories from <paramref name="runtimeDir"/>.</summary>
    /// <param name="runtimeDir">The repo's runtime dir: only Pen writes in it.</param>
    /// <param name="dir">The directory whose own store is left out.</param>
    /// <returns>
    /// A store for each other trust-* file there, in ordinal order of the directory it names; none when the runtime
    /// dir can't be listed.
    /// </returns>
    /// <remarks>
    /// Each file names its directory on its second line. One whose name isn't trust-&lt;hash(that dir)&gt; is skipped,
    /// as are the empty lock files, and each is loaded as <see cref="Load"/> does, so a corrupt one approves nothing.
    /// These are Pen's own records of what was approved for this repo, the stores of worktrees removed since and of
    /// directories that are now something else included, never anything a sandbox can write (as a worktree's gitdir
    /// file).
    /// </remarks>
    public static IReadOnlyList<TrustStore> LoadOthers(string runtimeDir, string dir)
    {
        string[] paths;
        try
        {
            paths = Directory.GetFiles(runtimeDir, "trust-*");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var ownPath = GetPath(runtimeDir, dir);
        var stores = new List<TrustStore>();
        foreach (var path in paths)
        {
            if (path == ownPath || ReadDirLine(path) is not { } other || other == dir)
                continue;
            if (Path.GetFileName(path) != Path.GetFileName(GetPath(runtimeDir, other)))
                continue;
            stores.Add(Load(runtimeDir, other));
        }
        return [.. stores.OrderBy(store => store.Dir, StringComparer.Ordinal)];
    }

    /// <summary>Reads the directory a store file at <paramref name="path"/> names, on its second line.</summary>
    /// <returns>The directory, or null when the file can't be read or doesn't start as a store does.</returns>
    private static string? ReadDirLine(string path)
    {
        if (Native.ReadRegularFileOrNull(path) is not { } text)
            return null;
        var lines = text.Split('\n', 3);
        if (lines.Length < 3 || lines[0] != Header || !lines[1].StartsWith("dir ", StringComparison.Ordinal))
            return null;
        return lines[1]["dir ".Length..];
    }

    private static TrustStore Read(string path, string dir)
    {
        if (Native.ReadRegularFileOrNull(path) is { } text && Parse(text, path, dir) is { } store)
            return store;
        return new TrustStore(path, dir);
    }

    /// <summary>Parses the store file's <paramref name="text"/>.</summary>
    /// <returns>The store, or null if the text is corrupt in any way, or names another directory.</returns>
    private static TrustStore? Parse(string text, string path, string dir)
    {
        if (!text.EndsWith('\n'))
            return null;
        var lines = text[..^1].Split('\n');
        if (lines.Length < 2 || lines[0] != Header || lines[1] != "dir " + dir)
            return null;

        var store = new TrustStore(path, dir);
        foreach (var line in lines.Skip(2))
        {
            if (!store.TryAddLine(line))
                return null;
        }
        return store;
    }

    /// <summary>Adds the approval on one <paramref name="line"/> of the file.</summary>
    /// <returns>False if the line isn't an approval in its strict shape, or a second layer hash.</returns>
    private bool TryAddLine(string line)
    {
        var space = line.IndexOf(' ');
        var kind = space < 0 ? line : line[..space];
        var value = space < 0 ? null : line[(space + 1)..];
        switch (kind)
        {
            case "allow" when value is not null && IsAllowEntry(value):
                AddAllowEntry(value);
                return true;
            case "github_owner" when value is not null && IsOwner(value):
                _owners.Add(value);
                return true;
            case "tool" when value is not null && ToolSpec.IsCanonicalText(value):
                _tools.Add(value);
                return true;
            case "tool-allow" when value is not null && IsToolDomain(value):
                _toolDomains.Add(value);
                return true;
            case "docker" when value is null:
                Docker = true;
                return true;
            case "layer" when value is not null && IsHash(value) && LayerHash is null:
                LayerHash = value;
                return true;
            default:
                return false;
        }
    }

    private static bool IsDomain(string value) => EgressDomains.IsValidDomain(value);

    /// <summary>
    /// Whether <paramref name="value"/> may be an allow line's: a domain, or <see cref="EgressDomains.AnyDomain"/>.
    /// </summary>
    /// <remarks>Only allow lines take "*": a tool-allow line's domain is always a domain.</remarks>
    private static bool IsAllowEntry(string value) => EgressDomains.IsValidAllowEntry(value);

    private void AddAllowEntry(string entry)
    {
        if (entry == EgressDomains.AnyDomain)
            _anyDomain = true;
        else if (_domains.Add(entry))
            _domainSet = null;
    }

    private static bool IsOwner(string value) =>
        TomlReader.OwnerRegex().IsMatch(value) && value == value.ToLowerInvariant();

    private static bool IsToolDomain(string value) =>
        value.Split(' ') is [var tool, var domain] && ToolSpec.IsCanonicalText(tool) && IsDomain(domain);

    private static bool IsHash(string value) => value.Length == 64 && value.All(c => char.IsAsciiHexDigitLower(c));

    /// <summary>
    /// Whether the allow entry <paramref name="domain"/> is approved as written, or under an approved wildcard.
    /// </summary>
    /// <remarks>
    /// example.com doesn't cover .example.com. An approved <see cref="EgressDomains.AnyDomain"/> covers that entry and
    /// nothing else, so it approves no domain by name.
    /// </remarks>
    public bool CoversDomain(string domain) =>
        domain == EgressDomains.AnyDomain ? _anyDomain : (_domainSet ??= new(_domains)).Covers(domain);

    /// <summary>Whether <paramref name="owner"/> is approved as a github_owner, ignoring case.</summary>
    public bool CoversOwner(string owner) => _owners.Contains(owner.ToLowerInvariant());

    /// <summary>Whether <paramref name="tool"/> is approved at exactly its version.</summary>
    /// <remarks>24.04 doesn't cover 24.4.</remarks>
    public bool CoversTool(ToolSpec tool) => _tools.Contains(tool.ToString());

    /// <summary>Whether <paramref name="domain"/> is approved for <paramref name="tool"/>, as written.</summary>
    /// <remarks>An allow domain or a wildcard doesn't count.</remarks>
    public bool CoversToolDomain(ToolSpec tool, string domain) => _toolDomains.Contains($"{tool} {domain}");

    /// <summary>
    /// Whether this store approves everything <paramref name="other"/> does, its layer aside with
    /// <paramref name="exceptLayer"/>.
    /// </summary>
    /// <remarks>
    /// Each item counts as <see cref="CoversDomain"/> and the other Covers methods take it, so a domain under an
    /// approved wildcard counts, and "*" and named domains count apart.
    /// </remarks>
    public bool ApprovesAllOf(TrustStore other, bool exceptLayer) =>
        (!other._anyDomain || _anyDomain)
        && other._domains.All(CoversDomain)
        && other._owners.IsSubsetOf(_owners)
        && other._tools.IsSubsetOf(_tools)
        && other._toolDomains.IsSubsetOf(_toolDomains)
        && (!other.Docker || Docker)
        && (exceptLayer || other.LayerHash is null || other.LayerHash == LayerHash);

    /// <summary>Selects the project tools approved along with every domain they bring.</summary>
    public IReadOnlyList<ToolSpec> SelectApprovedTools(IEnumerable<ToolSpec> tools, RecipeCatalog catalog) =>
        [.. tools.Where(tool => CoversTool(tool)
                && ToolSpec.ListDomains([tool], catalog).All(domain => CoversToolDomain(tool, domain)))];

    /// <summary>Records everything in <paramref name="request"/>.</summary>
    /// <returns>The store as written.</returns>
    /// <exception cref="PenException">
    /// When its layer has a problem, so it can't be approved, or another Pen held the lock throughout the wait.
    /// </exception>
    public TrustStore Approve(TrustRequest request) =>
        TryApprove(request, _ => true, out var written) ? written : throw new UnreachableException();

    /// <summary>
    /// Records everything in <paramref name="request"/>, if <paramref name="stillHolds"/> still says so of the file's
    /// approvals as they are when it's written.
    /// </summary>
    /// <param name="request">What's approved.</param>
    /// <param name="stillHolds">Checks the store as read under the lock the write holds, just before the write.</param>
    /// <param name="written">The store as written, when it was.</param>
    /// <returns>False, with nothing written, when <paramref name="stillHolds"/> says no.</returns>
    /// <exception cref="PenException">
    /// When its layer has a problem, so it can't be approved, or another Pen held the lock throughout the wait.
    /// </exception>
    public bool TryApprove(
        TrustRequest request,
        Func<TrustStore, bool> stillHolds,
        [NotNullWhen(true)] out TrustStore? written)
    {
        if (request.Layer is LayerRequest.Uncheckable(var problem))
            throw new PenException($"can't approve .pen/: {problem}");
        written = SaveWith(
            domains: request.Domains,
            owner: request.GitHubOwner,
            docker: request.Docker,
            layerHash: (request.Layer as LayerRequest.Unapproved)?.Hash,
            tools: request.Tools,
            stillHolds);
        return written is not null;
    }

    /// <summary>Records domains the user typed.</summary>
    /// <returns>The store as written.</returns>
    /// <exception cref="PenException">Another Pen held the lock throughout the wait.</exception>
    public TrustStore ApproveDomains(IEnumerable<string> domains) =>
        SaveWith(domains: domains, owner: null, docker: false, layerHash: null, tools: [], _ => true)
            ?? throw new UnreachableException();

    /// <summary>
    /// Saves the file's current approvals together with these, if <paramref name="stillHolds"/> says so of the file's
    /// approvals as read under the lock, before anything is added.
    /// </summary>
    /// <returns>The store as written, or null when <paramref name="stillHolds"/> says no.</returns>
    /// <exception cref="PenException">
    /// When a value isn't its strict shape, or another Pen held the lock throughout the wait: then nothing is written.
    /// </exception>
    /// <remarks>
    /// It adds to what the file holds now, since another Pen may have approved something since this store was read
    /// (losing that would only ask again), and replaces it by rename, so it's never seen half-written. Every write
    /// holds the directory's lock from that read to the rename, so no other write lands between them and is lost.
    /// <paramref name="stillHolds"/> sees the same store that's written.
    /// </remarks>
    private TrustStore? SaveWith(
        IEnumerable<string> domains,
        string? owner,
        bool docker,
        string? layerHash,
        IEnumerable<ToolRequest> tools,
        Func<TrustStore, bool> stillHolds)
    {
        using var held = TakeLock();
        var next = Read(_path, Dir);
        if (!stillHolds(next))
            return null;
        next.AddDomains(domains);
        if (owner is not null)
            next.AddOwner(owner);
        if (layerHash is not null)
            next.AddLayerHash(layerHash);
        foreach (var request in tools)
            next.AddTool(request);
        next.Docker |= docker;
        if (Dir.Contains('\n'))
            throw new PenException("can't record approvals for a directory whose path contains a newline");
        next.WriteFile();
        return next;
    }

    /// <summary>Takes the directory's lock, which each write holds from reading the file to replacing it.</summary>
    /// <returns>The lock, at the store's path with .lock added.</returns>
    /// <exception cref="PenException">Another Pen held it throughout the wait.</exception>
    /// <remarks>
    /// Nothing else is locked while it's held, and it's held only to read, check and replace one small file, so the
    /// wait is short, and counted in tries.
    /// </remarks>
    [SuppressMessage("Reliability", "CA2000", Justification = "The lock is returned to the caller, which disposes it")]
    private FileLock TakeLock()
    {
        var path = _path + ".lock";
        for (var tries = 1; ; tries++)
        {
            if (FileLock.TryTake(path, exclusive: true) is { } held)
                return held;
            if (tries == LockTries)
            {
                throw new PenException(
                    "another pen is still recording approvals for this directory", hint: "try again");
            }
            Retry.Wait(LockPoll);
        }
    }

    private void AddDomains(IEnumerable<string> domains)
    {
        foreach (var domain in domains)
        {
            if (!IsAllowEntry(domain))
                throw new PenException($"can't approve {Out.Field(domain)}: it isn't a domain");
            AddAllowEntry(domain);
        }
    }

    private void AddOwner(string owner)
    {
        var lower = owner.ToLowerInvariant();
        if (!IsOwner(lower))
            throw new PenException($"can't approve {Out.Field(owner)}: it isn't a GitHub owner name");
        _owners.Add(lower);
    }

    private void AddLayerHash(string layerHash)
    {
        if (!IsHash(layerHash))
            throw new PenException($"can't approve {Out.Field(layerHash)}: it isn't a hash");
        LayerHash = layerHash;
    }

    private void AddTool(ToolRequest request)
    {
        var text = request.Tool.ToString();
        if (!ToolSpec.IsCanonicalText(text))
            throw new PenException($"can't approve {Out.Field(text)}: it isn't a tool");
        _tools.Add(text);
        foreach (var domain in request.Domains)
        {
            if (!IsDomain(domain))
                throw new PenException($"can't approve {Out.Field(domain)}: it isn't a domain");
            _toolDomains.Add($"{text} {domain}");
        }
    }

    /// <summary>Writes the store's file, with mode 600, through a temporary file renamed over it.</summary>
    private void WriteFile()
    {
        var lines = new List<string> { Header, "dir " + Dir };
        if (_anyDomain)
            lines.Add("allow " + EgressDomains.AnyDomain);
        lines.AddRange(_domains.Order(StringComparer.Ordinal).Select(domain => "allow " + domain));
        lines.AddRange(_owners.Order(StringComparer.Ordinal).Select(owner => "github_owner " + owner));
        lines.AddRange(_tools.Order(StringComparer.Ordinal).Select(tool => "tool " + tool));
        lines.AddRange(_toolDomains.Order(StringComparer.Ordinal).Select(domain => "tool-allow " + domain));
        if (Docker)
            lines.Add("docker");
        if (LayerHash is not null)
            lines.Add("layer " + LayerHash);

        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var temporary = $"{_path}.{Environment.ProcessId}.tmp";
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                UnixCreateMode = mode,
            };
            using (var stream = new FileStream(temporary, options))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n"));
                stream.Flush(flushToDisk: true);
            }
            File.SetUnixFileMode(temporary, mode); // in case a stale tmp existed with another mode
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
