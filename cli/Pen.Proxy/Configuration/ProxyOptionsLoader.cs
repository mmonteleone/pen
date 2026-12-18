using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.Configuration;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Watching;
using Pen.Shared.Control;
using Pen.Shared.Git;

namespace Pen.Proxy.Configuration;

/// <summary>Reads proxy.json into validated <see cref="ProxyOptions"/>.</summary>
internal static class ProxyOptionsLoader
{
    /// <summary>The environment variable that names proxy.json.</summary>
    public const string PathVariable = "PEN_PROXY_CONFIG";

    /// <summary>Where proxy.json is when <see cref="PathVariable"/> is unset or empty.</summary>
    public const string DefaultPath = "/etc/pen-proxy/proxy.json";

    /// <summary>Parses as the JSON configuration provider does.</summary>
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>Chooses proxy.json's path from the value of <see cref="PathVariable"/>.</summary>
    /// <param name="fromEnvironment">The variable's value, or null when it's unset.</param>
    /// <returns>The variable's value, or <see cref="DefaultPath"/> when it's unset or empty.</returns>
    public static string ResolvePath(string? fromEnvironment) =>
        string.IsNullOrEmpty(fromEnvironment) ? DefaultPath : fromEnvironment;

    /// <summary>How long <see cref="LoadAsync"/> keeps trying a proxy.json that may be mid-replacement.</summary>
    internal static readonly TimeSpan TransientRetryWindow = TimeSpan.FromSeconds(3);

    /// <summary>How long <see cref="LoadAsync"/> waits between tries.</summary>
    internal static readonly TimeSpan TransientRetryDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>Loads the options as <see cref="Load"/> does, trying again for up to
    /// <see cref="TransientRetryWindow"/> while the failure is one a replacement in progress can cause.</summary>
    /// <remarks>The server reads proxy.json at every start, a restart included, and pen may be replacing it then.
    /// Trying again here keeps such a start from failing, or from starting with a policy it didn't read whole.
    /// </remarks>
    /// <param name="path">proxy.json's absolute path.</param>
    /// <param name="timeProvider">The clock for the wait between tries.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>The options.</returns>
    /// <exception cref="ProxyConfigurationException">The file is invalid, or still fails once the window is over.
    /// </exception>
    public static async Task<ProxyOptions> LoadAsync(
        string path, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        while (true)
        {
            try
            {
                return Load(path);
            }
            catch (ProxyConfigurationException ex) when (ex.MayBeTransient
                && timeProvider.GetElapsedTime(started) < TransientRetryWindow)
            {
                // Tried again below.
            }
            await Task.Delay(TransientRetryDelay, timeProvider, cancellationToken);
        }
    }

    /// <summary>Reads, binds and validates the options in the file at <paramref name="path"/>.</summary>
    /// <param name="path">proxy.json's absolute path.</param>
    /// <returns>The options, with defaults for the settings the file leaves out.</returns>
    /// <exception cref="ProxyConfigurationException">The file can't be read, isn't JSON, has a key no option
    /// declares or one repeated, has a value of the wrong type or shape, or fails validation.</exception>
    public static ProxyOptions Load(string path)
    {
        IConfigurationRoot configuration;
        JsonDocument document;
        try
        {
            var bytes = File.ReadAllBytes(path);
            var start = CountByteOrderMark(bytes);
            // The configuration parser refuses a root that isn't an object and a repeated key holding a value, so the
            // document is parsed only once the configuration is built, with the parser's own leniency. The shape walk
            // refuses the repeated keys the parser merges.
            using (var stream = new MemoryStream(bytes, start, bytes.Length - start, writable: false))
                configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
            document = JsonDocument.Parse(bytes.AsMemory(start), DocumentOptions);
        }
        // Exception messages are resource keys in the published build (UseSystemResourceKeys), so the common
        // failures are worded here.
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new ProxyConfigurationException($"can't read {path}: no such file", ex) { MayBeTransient = true };
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException && Directory.Exists(path))
        {
            throw new ProxyConfigurationException($"can't read {path}: it's a directory", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new ProxyConfigurationException($"can't read {path}: permission denied", ex);
        }
        catch (IOException ex)
        {
            // On Unix the code is the errno.
            throw new ProxyConfigurationException($"can't read {path}: I/O error (code {ex.HResult})", ex)
            {
                MayBeTransient = true,
            };
        }
        catch (Exception ex) when (ex is FormatException or JsonException or InvalidDataException)
        {
            throw new ProxyConfigurationException(DescribeInvalidJson(path, ex), ex) { MayBeTransient = true };
        }

        using (document)
            RejectMisshapenValues(path, document.RootElement, ProxyOptionsShape.Default.ProxyOptions);
        ProxyOptions? options;
        try
        {
            options = configuration.Get<ProxyOptions>(binder => binder.ErrorOnUnknownConfiguration = true);
        }
        catch (InvalidOperationException ex)
        {
            throw new ProxyConfigurationException($"invalid {path}: {ex.Message}", ex);
        }

        // An empty object binds to nothing: every setting keeps its default.
        options ??= new ProxyOptions();
        var result = new ProxyOptionsValidator().Validate(null, options);
        if (result.Failed)
            throw new ProxyConfigurationException($"invalid {path}: {result.FailureMessage}");
        if (options.ShutdownTimeout < TimeSpan.Zero || options.ShutdownTimeout > ProxyOptions.MaxShutdownTimeout)
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: ShutdownTimeout must be from 00:00:00 to {ProxyOptions.MaxShutdownTimeout}");
        }
        if (options.Control.HandshakeTimeout <= TimeSpan.Zero ||
            options.Control.HandshakeTimeout > ControlOptions.MaxHandshakeTimeout)
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: Control:HandshakeTimeout must be more than 00:00:00 and at most " +
                $"{ControlOptions.MaxHandshakeTimeout}");
        }
        CheckSocketPath(path, options.Control.SocketPath);
        if (options.Events.Directory is { } eventDirectory && !Path.IsPathFullyQualified(eventDirectory))
            throw new ProxyConfigurationException($"invalid {path}: Events:Directory must be an absolute path");
        CheckEgress(path, options.Egress);
        CheckGitFilter(path, options);
        CheckWatcher(path, options);
        CheckProtect(path, options);
        CheckPolicy(path, options.Policy);
        return options;
    }

    /// <summary>Measures the UTF-8 byte order mark at the start of <paramref name="bytes"/>, which is skipped.
    /// </summary>
    /// <returns>Its length, or 0 when there's none.</returns>
    private static int CountByteOrderMark(byte[] bytes)
    {
        var preamble = Encoding.UTF8.Preamble;
        return bytes.AsSpan().StartsWith(preamble) ? preamble.Length : 0;
    }

    /// <summary>Checks that the starting policy's entries are domains the proxy can match.</summary>
    /// <exception cref="ProxyConfigurationException">One isn't.</exception>
    private static void CheckPolicy(string path, PolicyOptions policy)
    {
        if (policy.ToData().FindInvalidEntry() is { } invalid)
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: Policy has '{invalid}', which isn't a lowercase domain or .domain wildcard");
        }
    }

    /// <summary>Refuses JSON whose kind doesn't match the options' shape, at any depth: a value where an object or
    /// a list belongs, an object or a list where a value belongs, null anywhere, an empty list element, and a name
    /// that's empty, holds the configuration key delimiter or repeats another in its object.</summary>
    /// <remarks>The binder silently keeps the defaults for such a setting, even with
    /// <c>ErrorOnUnknownConfiguration</c>; configuration can't tell <c>[]</c> from <c>""</c>, drops an empty list
    /// element, reads a name with the delimiter as a path, and merges repeated objects and lists. So the walk reads
    /// the JSON itself. Keys the options don't declare are left for the binder to report.</remarks>
    /// <param name="path">proxy.json's path, for the message.</param>
    /// <param name="root">proxy.json's root object.</param>
    /// <param name="shape">The shape of the options <paramref name="root"/> binds to.</param>
    /// <exception cref="ProxyConfigurationException">A setting's JSON has the wrong kind.</exception>
    internal static void RejectMisshapenValues(string path, JsonElement root, JsonTypeInfo shape) =>
        RejectMisshapenMembers(path, root, shape, prefix: null);

    /// <summary>Checks each member of <paramref name="element"/>, an object, against <paramref name="shape"/>.
    /// </summary>
    /// <remarks><paramref name="prefix"/> is <paramref name="element"/>'s configuration path, or null at the root.
    /// </remarks>
    private static void RejectMisshapenMembers(string path, JsonElement element, JsonTypeInfo shape, string? prefix)
    {
        // Configuration keys are case-insensitive, as the binder matches them.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in element.EnumerateObject())
        {
            if (member.Name.Length == 0
                || member.Name.Contains(ConfigurationPath.KeyDelimiter, StringComparison.Ordinal))
            {
                var where = prefix is null ? "" : $" in {prefix}";
                throw new ProxyConfigurationException($"invalid {path}: '{member.Name}'{where} isn't a setting name");
            }
            if (!seen.Add(member.Name))
                throw new ProxyConfigurationException($"invalid {path}: {Join(prefix, member.Name)} is repeated");
            if (FindChildShape(shape, member.Name) is { } memberShape)
                RejectMisshapenValue(path, member.Value, memberShape, Join(prefix, member.Name));
        }
    }

    /// <summary>Checks that <paramref name="value"/> has the kind <paramref name="shape"/> expects, then its
    /// members or elements.</summary>
    /// <remarks><paramref name="key"/> is <paramref name="value"/>'s configuration path, for the message.</remarks>
    private static void RejectMisshapenValue(string path, JsonElement value, JsonTypeInfo shape, string key)
    {
        if (value.ValueKind is JsonValueKind.Null)
            throw new ProxyConfigurationException($"invalid {path}: {key} must not be null");
        switch (shape.Kind)
        {
            case JsonTypeInfoKind.None:
                if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    throw new ProxyConfigurationException($"invalid {path}: {key} must be a value");
                return;
            case JsonTypeInfoKind.Enumerable:
                if (value.ValueKind is not JsonValueKind.Array)
                    throw new ProxyConfigurationException($"invalid {path}: {key} must be a list");
                if (shape.ElementType is not { } elementType)
                    return;
                var elementShape = shape.Options.GetTypeInfo(elementType);
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    var itemKey = Join(key, index.ToString(CultureInfo.InvariantCulture));
                    RejectMisshapenValue(path, item, elementShape, itemKey);
                    if (item.ValueKind is JsonValueKind.String && item.ValueEquals(string.Empty))
                        throw new ProxyConfigurationException($"invalid {path}: {itemKey} must not be empty");
                    index++;
                }
                return;
            default:
                if (value.ValueKind is not JsonValueKind.Object)
                    throw new ProxyConfigurationException($"invalid {path}: {key} must be an object");
                RejectMisshapenMembers(path, value, shape, key);
                return;
        }
    }

    private static string Join(string? prefix, string key) =>
        prefix is null ? key : ConfigurationPath.Combine(prefix, key);

    /// <summary>Finds the shape of <paramref name="shape"/>'s member or element named <paramref name="key"/>.
    /// </summary>
    /// <returns>The member's shape, or null when <paramref name="shape"/> declares no such member.</returns>
    private static JsonTypeInfo? FindChildShape(JsonTypeInfo shape, string key)
    {
        switch (shape.Kind)
        {
            case JsonTypeInfoKind.Object:
                foreach (var property in shape.Properties)
                {
                    // Configuration keys are case-insensitive, as the binder matches them.
                    if (string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
                        return shape.Options.GetTypeInfo(property.PropertyType);
                }
                return null;
            case JsonTypeInfoKind.Enumerable or JsonTypeInfoKind.Dictionary when shape.ElementType is { } element:
                return shape.Options.GetTypeInfo(element);
            default:
                return null;
        }
    }

    /// <summary>Checks the egress proxy's listen address, timeouts and held connections' limit.</summary>
    /// <exception cref="ProxyConfigurationException">The address isn't an IP address or
    /// <see cref="ProxyConfigFile.InternalNetwork"/>, a timeout isn't more than zero and at most
    /// <see cref="EgressOptions.MaxTimeout"/>, or <see cref="EgressAskOptions.MaxHeldConnections"/> isn't below
    /// <see cref="EgressOptions.MaxConnections"/>.</exception>
    private static void CheckEgress(string path, EgressOptions egress)
    {
        if (egress.ListenAddress != ProxyConfigFile.InternalNetwork && !IPAddress.TryParse(egress.ListenAddress, out _))
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: Egress:ListenAddress must be an IP address or {ProxyConfigFile.InternalNetwork}");
        }
        CheckTimeout(path, "Egress:RequestTimeout", egress.RequestTimeout);
        CheckTimeout(path, "Egress:ConnectTimeout", egress.ConnectTimeout);
        CheckTimeout(path, "Egress:IdleTimeout", egress.IdleTimeout);
        CheckTimeout(path, "Egress:Ask:HoldTimeout", egress.Ask.HoldTimeout);
        if (egress.Ask.MaxHeldConnections >= egress.MaxConnections)
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: Egress:Ask:MaxHeldConnections must be below Egress:MaxConnections " +
                $"({egress.MaxConnections})");
        }
    }

    /// <summary>Checks the git filter's exports and time spans.</summary>
    /// <exception cref="ProxyConfigurationException">An export isn't of its form, repeats another's root or is inside
    /// another, the git filter runs with none, or a time span is outside its range.</exception>
    /// <remarks>Each export is mounted over its own fail-closed mount, which a mount of the filter over a directory
    /// holding it would hide.</remarks>
    private static void CheckGitFilter(string path, ProxyOptions options)
    {
        var gitFilter = options.GitFilter;
        HashSet<string> roots = new(StringComparer.Ordinal);
        for (var i = 0; i < gitFilter.Exports.Count; i++)
        {
            var export = gitFilter.Exports[i];
            if (export.Root is not { } root || !IsExportRoot(root))
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: GitFilter:Exports:{i}:Root must be an absolute path in normal form, not /, " +
                    "with no control character");
            }
            if (!roots.Add(root))
                throw new ProxyConfigurationException($"invalid {path}: GitFilter:Exports:{i}:Root repeats another's");
            if (gitFilter.Exports.Any(other =>
                other.Root is { } outer && root.StartsWith(outer + "/", StringComparison.Ordinal)))
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: GitFilter:Exports:{i}:Root is inside another export");
            }
            if (!Enum.IsDefined(export.Kind))
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: GitFilter:Exports:{i}:Kind must be GitDir or WorkingTree");
            }
            if (export.Pinned && export.Kind is not GitFilterExportKind.GitDir)
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: GitFilter:Exports:{i}:Pinned is only for a GitDir export");
            }
            if ((export.Worktrees.Count > 0 || !export.MainWorktree) && export.Kind is not GitFilterExportKind.GitDir)
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: GitFilter:Exports:{i}:Worktrees and MainWorktree are only for a GitDir export");
            }
            for (var j = 0; j < export.Worktrees.Count; j++)
            {
                if (export.Worktrees[j] is not { } name || !IsEntryName(name))
                {
                    throw new ProxyConfigurationException(
                        $"invalid {path}: GitFilter:Exports:{i}:Worktrees:{j} must be one name, not . or .., with no " +
                        "control character");
                }
            }
        }
        if (gitFilter.Exports.Count > ProxyConfigFile.MaxExports)
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: GitFilter:Exports must name at most {ProxyConfigFile.MaxExports} exports");
        }
        if (gitFilter.Exports.Count == 0 && options.Features.Contains(GitFilterFeature.FeatureName))
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: GitFilter:Exports must name an export for the " +
                $"{GitFilterFeature.FeatureName} feature");
        }
        CheckTimeSpan(
            path,
            "GitFilter:KeptDescriptorIdleTimeout",
            gitFilter.KeptDescriptorIdleTimeout,
            GitFilterOptions.MinKeptDescriptorIdleTimeout);
        CheckTimeSpan(
            path, "GitFilter:RacyListingWindow", gitFilter.RacyListingWindow, GitFilterOptions.MinRacyListingWindow);
        CheckTimeSpan(
            path, "GitFilter:UntrustedListingLifetime", gitFilter.UntrustedListingLifetime, TimeSpan.Zero);
        CheckTimeSpan(
            path,
            "GitFilter:ExportCheckInterval",
            gitFilter.ExportCheckInterval,
            GitFilterOptions.MinExportCheckInterval);
        CheckTimeSpan(
            path,
            "GitFilter:SnapshotPatience",
            gitFilter.SnapshotPatience,
            TimeSpan.Zero,
            GitFilterOptions.MaxSnapshotPatience);
    }

    /// <summary>Tells whether <paramref name="root"/> can be an export's root: an absolute path in normal form (no
    /// empty, "." or ".." name, no trailing '/'), not "/", and with no control character, as start.sh passes it on
    /// and pen-proxy logs it.</summary>
    private static bool IsExportRoot(string root) =>
        root.Length > 1
        && Path.IsPathFullyQualified(root)
        && Path.GetFullPath(root) == root
        && !root.EndsWith('/')
        && !root.Any(char.IsControl);

    /// <summary>Tells whether <paramref name="name"/> can name an entry in a git dir's worktrees/: one name, not "." or
    /// "..", with no control character.</summary>
    private static bool IsEntryName(string name) =>
        name is not ("" or "." or "..") && !name.Contains('/', StringComparison.Ordinal) && !name.Any(char.IsControl);

    /// <summary>Checks the watcher's paths and time spans, and that it has a tree when it runs.</summary>
    /// <exception cref="ProxyConfigurationException">A path isn't of its form, a time span is outside its range, or
    /// the watcher runs without a tree.</exception>
    private static void CheckWatcher(string path, ProxyOptions options)
    {
        var watcher = options.Watcher;
        if (watcher.Tree is { } tree && !Path.IsPathFullyQualified(tree))
            throw new ProxyConfigurationException($"invalid {path}: Watcher:Tree must be an absolute path");
        if (watcher.Tree is null && options.Features.Contains(TreeWatcher.FeatureName))
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: Watcher:Tree must be set for the {TreeWatcher.FeatureName} feature");
        }
        if (watcher.GitDir is { } gitDir)
        {
            if (!Path.IsPathFullyQualified(gitDir))
                throw new ProxyConfigurationException($"invalid {path}: Watcher:GitDir must be an absolute path");
            if (watcher.Tree is { } watched
                && Path.TrimEndingDirectorySeparator(gitDir) == Path.TrimEndingDirectorySeparator(watched))
            {
                throw new ProxyConfigurationException($"invalid {path}: Watcher:GitDir must not be Watcher:Tree");
            }
        }
        for (var i = 0; i < watcher.Kept.Count; i++)
        {
            if (!IsKeptPath(watcher.Kept[i]))
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: Watcher:Kept:{i} must be a relative path with '/' between names, ending in .git");
            }
        }
        HashSet<string> keptFileDirectories = new(StringComparer.Ordinal);
        for (var i = 0; i < watcher.KeptFiles.Count; i++)
        {
            var kept = watcher.KeptFiles[i];
            if (kept.Path is not { } keptPath || !IsKeptPath(keptPath))
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: Watcher:KeptFiles:{i}:Path must be a relative path with '/' between names, " +
                    "ending in .git");
            }
            var slash = keptPath.LastIndexOf('/');
            if (!keptFileDirectories.Add(slash < 0 ? "" : keptPath[..slash]))
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: Watcher:KeptFiles:{i}:Path is in the same directory as another's");
            }
            if (kept.Content is not { Length: > 0 } content
                || content.Contains('\0', StringComparison.Ordinal)
                || Encoding.UTF8.GetByteCount(content) > TreeRules.MaxGitFileBytes)
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: Watcher:KeptFiles:{i}:Content must be text of 1 to {TreeRules.MaxGitFileBytes} " +
                    "bytes with no NUL");
            }
        }
        for (var i = 0; i < watcher.CommonDirs.Count; i++)
        {
            var commonDir = watcher.CommonDirs[i];
            if (!IsOutsideTree(watcher, commonDir)
                || !options.GitFilter.Exports.Any(export => export.Pinned && export.Root == commonDir))
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: Watcher:CommonDirs:{i} must be the root of a pinned GitFilter export outside " +
                    "Watcher:Tree");
            }
        }
        for (var i = 0; i < watcher.LinkDirs.Count; i++)
        {
            if (!IsOutsideTree(watcher, watcher.LinkDirs[i]))
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: Watcher:LinkDirs:{i} must be an absolute path in normal form outside " +
                    "Watcher:Tree, not holding it");
            }
        }
        for (var i = 0; i < watcher.Kept.Count; i++)
        {
            if (!IsPinnedExportRoot(options, watcher.Kept[i]))
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: Watcher:Kept:{i} must be the root of a pinned GitFilter export in Watcher:Tree");
            }
        }
        CheckTimeSpan(
            path,
            "Watcher:RewatchInterval",
            watcher.RewatchInterval,
            WatcherOptions.MinRewatchInterval,
            WatcherOptions.MaxRewatchInterval);
        CheckTimeSpan(
            path, "Watcher:GitFilePatience", watcher.GitFilePatience, TimeSpan.Zero, WatcherOptions.MaxGitFilePatience);
        CheckTimeSpan(path, "Watcher:MaxLag", watcher.MaxLag, WatcherOptions.MinMaxLag, WatcherOptions.MaxMaxLag);
        CheckCanaryDirectory(path, watcher);
    }

    /// <summary>Checks the paths start.sh protects: each inside the watcher's tree, given once, after every directory
    /// holding it that's bound over itself, in no path made read-only, and clear of the git filter's exports; and that
    /// there's an events dir, where pen-proxy keeps its record of them.</summary>
    /// <exception cref="ProxyConfigurationException">A path isn't of its form or is out of place, a kind isn't known,
    /// there are more than <see cref="ProxyConfigFile.MaxProtectedPaths"/>, there's no events dir, or the check's
    /// interval is out of range.</exception>
    /// <remarks>pen-mount binds each over itself in the target, which is checked against what pen-proxy's container
    /// finds at the same path, through the watcher's tree. A directory bound over itself carries the mounts inside it
    /// along, so one may hold an export, whose filter start.sh mounts afterwards; but an export's filter would hide a
    /// mount inside it, and a path made read-only holds none, so nothing in it can be served.</remarks>
    private static void CheckProtect(string path, ProxyOptions options)
    {
        CheckTimeSpan(path, "Protect:CheckInterval", options.Protect.CheckInterval, ProtectOptions.MinCheckInterval);
        var paths = options.Protect.Paths;
        if (paths.Count > ProxyConfigFile.MaxProtectedPaths)
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: Protect:Paths must name at most {ProxyConfigFile.MaxProtectedPaths} paths");
        }
        var tree = options.Watcher.Tree is { } watched ? Path.TrimEndingDirectorySeparator(watched) : null;
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (var i = 0; i < paths.Count; i++)
        {
            var protectedPath = paths[i];
            if (protectedPath.Path is not { } at || !IsExportRoot(at) || tree is null
                || !at.StartsWith(tree + "/", StringComparison.Ordinal)
                || at.Length > ProxyConfigFile.MaxProtectedPathLength)
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: Protect:Paths:{i}:Path must be an absolute path in normal form, with no " +
                    $"control character, inside Watcher:Tree, of at most {ProxyConfigFile.MaxProtectedPathLength} " +
                    "characters");
            }
            if (!Enum.IsDefined(protectedPath.Kind))
            {
                throw new ProxyConfigurationException(
                    $"invalid {path}: Protect:Paths:{i}:Kind must be SelfBind or ReadOnly");
            }
            if (!seen.Add(at))
                throw new ProxyConfigurationException($"invalid {path}: Protect:Paths:{i}:Path repeats another's");
            for (var j = 0; j < paths.Count; j++)
            {
                if (paths[j].Path is not { } other || !at.StartsWith(other + "/", StringComparison.Ordinal))
                    continue;
                if (paths[j].Kind is ProtectedPathKind.ReadOnly)
                {
                    throw new ProxyConfigurationException(
                        $"invalid {path}: Protect:Paths:{i}:Path is inside a path made read-only");
                }
                if (j > i)
                {
                    throw new ProxyConfigurationException(
                        $"invalid {path}: Protect:Paths:{i}:Path comes before the directory holding it");
                }
            }
            foreach (var export in options.GitFilter.Exports)
            {
                if (export.Root is not { } root)
                    continue;
                var holds = root.StartsWith(at + "/", StringComparison.Ordinal);
                if (at == root || at.StartsWith(root + "/", StringComparison.Ordinal)
                    || (holds && protectedPath.Kind is ProtectedPathKind.ReadOnly))
                {
                    throw new ProxyConfigurationException(
                        $"invalid {path}: Protect:Paths:{i}:Path overlaps the GitFilter export {root}");
                }
            }
        }
        if (paths.Count > 0 && options.Events.Directory is null)
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: Protect:Paths needs Events:Directory, where pen-proxy keeps its record of them");
        }
    }

    /// <summary>Checks that the canary's directory is an absolute path outside the tree, where the agent can't make a
    /// canary come back.</summary>
    private static void CheckCanaryDirectory(string path, WatcherOptions watcher)
    {
        if (!Path.IsPathFullyQualified(watcher.CanaryDirectory))
            throw new ProxyConfigurationException($"invalid {path}: Watcher:CanaryDirectory must be an absolute path");
        if (watcher.Tree is not { } tree)
            return;
        var canary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(watcher.CanaryDirectory));
        var watched = Path.TrimEndingDirectorySeparator(Path.GetFullPath(tree));
        if (canary == watched || canary.StartsWith(watched + "/", StringComparison.Ordinal) || watched == "/")
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: Watcher:CanaryDirectory must be outside Watcher:Tree");
        }
    }

    /// <summary>Tells whether <paramref name="dir"/> is an absolute path in normal form (<see cref="IsExportRoot"/>)
    /// neither inside the watcher's tree nor holding it.</summary>
    private static bool IsOutsideTree(WatcherOptions watcher, string dir)
    {
        if (!IsExportRoot(dir))
            return false;
        if (watcher.Tree is not { } tree)
            return true;
        var trimmed = Path.TrimEndingDirectorySeparator(tree);
        return dir != trimmed
            && !dir.StartsWith(trimmed + "/", StringComparison.Ordinal)
            && !trimmed.StartsWith(dir + "/", StringComparison.Ordinal);
    }

    /// <summary>Tells whether <paramref name="kept"/>, under the watcher's tree, is the root of a pinned export the git
    /// filter serves: the watcher keeps only what the filter serves in its place.</summary>
    private static bool IsPinnedExportRoot(ProxyOptions options, string kept)
    {
        if (options.Watcher.Tree is not { } tree)
            return false;
        var root = Path.Join(Path.TrimEndingDirectorySeparator(tree), kept);
        return options.GitFilter.Exports.Any(export => export.Pinned && export.Root == root);
    }

    /// <summary>Tells whether <paramref name="kept"/> names a .git entry under the tree: names separated by single
    /// '/', none of them empty, "." or "..", the last a spelling of .git.</summary>
    private static bool IsKeptPath(string kept)
    {
        var names = kept.Split('/');
        return !kept.Contains('\0', StringComparison.Ordinal)
            && names.All(name => name is not ("" or "." or ".."))
            && DotGit.IsDotGit(names[^1]);
    }

    private static void CheckTimeSpan(string path, string key, TimeSpan value, TimeSpan min) =>
        CheckTimeSpan(path, key, value, min, GitFilterOptions.MaxTimeSpan);

    private static void CheckTimeSpan(string path, string key, TimeSpan value, TimeSpan min, TimeSpan max)
    {
        if (value < min || value > max)
            throw new ProxyConfigurationException($"invalid {path}: {key} must be from {min} to {max}");
    }

    private static void CheckTimeout(string path, string key, TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || timeout > EgressOptions.MaxTimeout)
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: {key} must be more than 00:00:00 and at most {EgressOptions.MaxTimeout}");
        }
    }

    /// <summary>Checks that the control socket's path is absolute and fits a Unix socket address.</summary>
    /// <exception cref="ProxyConfigurationException">It doesn't.</exception>
    private static void CheckSocketPath(string path, string socketPath)
    {
        if (!Path.IsPathFullyQualified(socketPath))
            throw new ProxyConfigurationException($"invalid {path}: Control:SocketPath must be an absolute path");
        if (Encoding.UTF8.GetByteCount(socketPath) > ControlOptions.MaxSocketPathBytes)
        {
            throw new ProxyConfigurationException(
                $"invalid {path}: Control:SocketPath must be at most {ControlOptions.MaxSocketPathBytes} bytes");
        }
    }

    /// <summary>Words why <paramref name="path"/> isn't usable JSON, naming the line of a syntax error.</summary>
    private static string DescribeInvalidJson(string path, Exception ex)
    {
        // The configuration parser wraps the reader's JsonException in a FormatException.
        var syntaxError = ex as JsonException ?? ex.InnerException as JsonException;
        return syntaxError?.LineNumber is { } line
            ? $"{path} isn't valid JSON at line {line + 1}"
            : $"{path} isn't valid JSON: it must be one object, with no setting repeated";
    }
}
