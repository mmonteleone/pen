using System.Globalization;
using System.Text;
using Pen.Proxy.Configuration;
using Pen.Proxy.Platform;
using Pen.Proxy.Protection;

namespace Pen.Proxy.GitFilter;

/// <summary>What start.sh and pen-proxy pass each other for the git filter: the mount targets <c>pen-proxy check</c>
/// gives start.sh (<see cref="FormatMountTargets"/>), and, in the environment, the descriptors of the FUSE
/// connections start.sh mounted them with (<see cref="DescriptorsVariable"/>), the device, inode and birth time of
/// each root it mounted over (<see cref="RootIdsVariable"/>), and the process it mounted them for
/// (<see cref="TargetVariable"/>).</summary>
/// <remarks>
/// The targets come from proxy.json alone: start.sh tries each export's root, in proxy.json's order, each over a
/// connection of its own, and hands pen-proxy a slot for each in that same order: the descriptor it mounted, or
/// <see cref="NotMounted"/> where pen-mount found no directory to mount over. So every target is an export, and no
/// export goes unaccounted for.
/// </remarks>
internal static class GitFilterHandoff
{
    /// <summary>The environment variable naming the descriptors start.sh opened /dev/fuse on and mounted,
    /// comma-separated, a slot for each export in proxy.json's order.</summary>
    public const string DescriptorsVariable = "PEN_PROXY_FUSE_FDS";

    /// <summary>The environment variable giving the device, inode and birth time pen-mount found at each export's
    /// root in this container as it mounted the filter over it, as <c>device:inode:birth</c> (decimal st_dev and
    /// st_ino, and the birth time as seconds and nanoseconds with a dot between, or <see cref="NotMounted"/> where the
    /// file system records none), comma-separated, a slot for each export in proxy.json's order,
    /// <see cref="NotMounted"/> where it mounted none.</summary>
    public const string RootIdsVariable = "PEN_PROXY_ROOT_IDS";

    /// <summary>What starts a mount target's line for a pinned export (<see cref="FormatMountTargets"/>): start.sh
    /// runs pen-mount with <c>--pinned</c> for it, which mounts only over the fail-closed mount the session started
    /// with.</summary>
    public const string PinnedPrefix = "pinned:";

    /// <summary>What starts a mount target's line for a read-only export (<see cref="FormatMountTargets"/>), before
    /// any <see cref="PinnedPrefix"/>: start.sh runs pen-mount with <c>--read-only</c> for it, which mounts the filter
    /// read-only.</summary>
    public const string ReadOnlyPrefix = "read-only:";

    /// <summary>The environment variable naming the PID whose mount namespace start.sh mounted the exports in.
    /// </summary>
    public const string TargetVariable = "PEN_PROXY_TARGET";

    /// <summary>The slot in <see cref="DescriptorsVariable"/> of an export start.sh didn't mount: pen-mount found no
    /// directory at its root, reached with no symlink on the way, in pen-proxy's container.</summary>
    public const string NotMounted = "-";

    /// <summary>Formats the mount targets <c>pen-proxy check</c> gives start.sh: each export's root, a line each, in
    /// proxy.json's order, a read-only export's after <see cref="ReadOnlyPrefix"/> and a pinned export's after
    /// <see cref="PinnedPrefix"/>, in that order.</summary>
    /// <param name="options">The options loaded from proxy.json, whose export roots hold no control character.
    /// </param>
    /// <returns>The lines, or empty without the git filter.</returns>
    public static string FormatMountTargets(ProxyOptions options)
    {
        if (!options.Features.Contains(GitFilterFeature.FeatureName))
            return "";
        var targets = new StringBuilder();
        foreach (var export in options.GitFilter.Exports)
        {
            targets.Append(export.ReadOnly ? ReadOnlyPrefix : "").Append(export.Pinned ? PinnedPrefix : "")
                .Append(export.Root).Append('\n');
        }
        return targets.ToString();
    }

    /// <summary>Tells whether an export's root can be mounted and served: a directory here, reached with no symlink
    /// on the way or at its end, as pen-mount requires before it mounts.</summary>
    /// <param name="root">The export's root, an absolute path in normal form.</param>
    public static bool IsServable(string root)
    {
        for (var end = root.IndexOf('/', 1); ; end = root.IndexOf('/', end + 1))
        {
            var directory = new DirectoryInfo(end < 0 ? root : root[..end]);
            if (!directory.Exists || directory.LinkTarget is not null)
                return false;
            if (end < 0)
                return true;
        }
    }

    /// <summary>Reads the descriptors start.sh handed over.</summary>
    /// <param name="options">The options loaded from proxy.json.</param>
    /// <param name="text">The value of <see cref="DescriptorsVariable"/>, or null when it's unset or empty.</param>
    /// <returns>A slot for each export in proxy.json's order, its descriptor or null where start.sh mounted none;
    /// none when the git filter doesn't run.</returns>
    /// <exception cref="ProxyConfigurationException">They're missing for the git filter, set without it, aren't each
    /// a descriptor above standard error's or <see cref="NotMounted"/>, repeat one, or aren't a slot for each export.
    /// </exception>
    public static IReadOnlyList<int?> ReadDescriptors(ProxyOptions options, string? text)
    {
        if (!options.Features.Contains(GitFilterFeature.FeatureName))
        {
            if (text is not null)
            {
                throw new ProxyConfigurationException(
                    $"{DescriptorsVariable} is set, but pen-proxy doesn't run {GitFilterFeature.FeatureName}");
            }
            return [];
        }

        if (text is null)
        {
            throw new ProxyConfigurationException(
                $"{GitFilterFeature.FeatureName} needs {DescriptorsVariable}, the descriptors start.sh mounted its " +
                "exports with");
        }
        List<int?> descriptors = [];
        foreach (var part in text.Split(','))
        {
            if (part == NotMounted)
            {
                descriptors.Add(null);
                continue;
            }
            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var descriptor)
                || descriptor < 3
                || part != descriptor.ToString(CultureInfo.InvariantCulture))
            {
                throw new ProxyConfigurationException(
                    $"{DescriptorsVariable} must list descriptors above 2 or {NotMounted}, comma-separated");
            }
            if (descriptors.Contains(descriptor))
                throw new ProxyConfigurationException($"{DescriptorsVariable} lists descriptor {descriptor} twice");
            descriptors.Add(descriptor);
        }
        var exports = options.GitFilter.Exports.Count;
        if (descriptors.Count != exports)
        {
            throw new ProxyConfigurationException(
                $"{DescriptorsVariable} lists {descriptors.Count} slots for the {exports} exports in proxy.json");
        }
        return descriptors;
    }

    /// <summary>Reads the pins of the pinned exports start.sh mounted.</summary>
    /// <param name="options">The options loaded from proxy.json.</param>
    /// <param name="descriptors">The descriptors <see cref="ReadDescriptors"/> read, a slot for each export.</param>
    /// <param name="text">The value of <see cref="RootIdsVariable"/>, or null when it's unset or empty.</param>
    /// <returns>The pins; none without the git filter.</returns>
    /// <exception cref="ProxyConfigurationException">The git filter runs and they're missing, aren't each
    /// <c>device:inode:birth</c> or <see cref="NotMounted"/>, aren't a slot for each export, name no root where a
    /// pinned export was mounted, or name one with no birth time where <see cref="GitFilterOptions.RequireBirthTime"/>
    /// holds.</exception>
    public static PinnedRoots ReadPins(ProxyOptions options, IReadOnlyList<int?> descriptors, string? text)
    {
        if (!options.Features.Contains(GitFilterFeature.FeatureName))
            return PinnedRoots.None;
        if (text is null)
        {
            throw new ProxyConfigurationException(
                $"{GitFilterFeature.FeatureName} needs {RootIdsVariable}, the roots start.sh mounted its exports over");
        }
        var parts = text.Split(',');
        var exports = options.GitFilter.Exports;
        if (parts.Length != exports.Count || descriptors.Count != exports.Count)
        {
            throw new ProxyConfigurationException(
                $"{RootIdsVariable} lists {parts.Length} slots for the {exports.Count} exports in proxy.json");
        }
        Dictionary<string, RootPin> pins = new(StringComparer.Ordinal);
        for (var i = 0; i < parts.Length; i++)
        {
            RootPin? id = parts[i] == NotMounted ? null : ParseId(parts[i]);
            if (!exports[i].Pinned || descriptors[i] is null)
                continue;
            pins[exports[i].Root!] = id ?? throw new ProxyConfigurationException(
                $"{RootIdsVariable} names no root for the pinned export {exports[i].Root}, which start.sh mounted");
            if (id.Value.BirthTime is null && options.GitFilter.RequireBirthTime)
            {
                throw new ProxyConfigurationException(
                    $"the file system of the pinned export {exports[i].Root} records no birth time here, so " +
                    "pen-proxy can't tell it from a directory made in its place once it's removed");
            }
        }
        return new PinnedRoots(pins);

        static RootPin ParseId(string part)
        {
            var fields = part.Split(':');
            var invariant = CultureInfo.InvariantCulture;
            if (fields.Length == 3
                && ulong.TryParse(fields[0], NumberStyles.None, invariant, out var device)
                && ulong.TryParse(fields[1], NumberStyles.None, invariant, out var inode)
                && TryParseBirthTime(fields[2], out var birthTime))
            {
                return new RootPin(new FileId(device, inode), birthTime);
            }
            throw new ProxyConfigurationException(
                $"{RootIdsVariable} must list device:inode:birth or {NotMounted}, comma-separated");
        }

        // As Native reads a statx birth time, to the same tick.
        static bool TryParseBirthTime(string text, out DateTime? birthTime)
        {
            birthTime = null;
            if (text == NotMounted)
                return true;
            var dot = text.IndexOf('.', StringComparison.Ordinal);
            var invariant = CultureInfo.InvariantCulture;
            if (dot <= 0
                || !long.TryParse(text.AsSpan(0, dot), NumberStyles.None, invariant, out var seconds)
                || !uint.TryParse(text.AsSpan(dot + 1), NumberStyles.None, invariant, out var nanoseconds)
                || nanoseconds >= 1_000_000_000
                || seconds > (DateTime.MaxValue - DateTime.UnixEpoch).Ticks / TimeSpan.TicksPerSecond)
            {
                return false;
            }
            birthTime = DateTime.UnixEpoch.AddTicks((seconds * TimeSpan.TicksPerSecond) + (nanoseconds / 100));
            return true;
        }
    }

    /// <summary>Reads the PID start.sh mounted the exports and protected the paths for.</summary>
    /// <param name="options">The options loaded from proxy.json.</param>
    /// <param name="text">The value of <see cref="TargetVariable"/>, or null when it's unset or empty.</param>
    /// <returns>The PID, or null when the git filter doesn't run and no path is protected.</returns>
    /// <exception cref="ProxyConfigurationException">The git filter runs or a path is protected, and it's missing or
    /// isn't a PID.</exception>
    public static int? ReadTarget(ProxyOptions options, string? text)
    {
        var filtering = options.Features.Contains(GitFilterFeature.FeatureName);
        if (!filtering && !ProtectWatch.IsEnabled(options))
            return null;
        if (text is null
            || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            || pid < 1
            || text != pid.ToString(CultureInfo.InvariantCulture))
        {
            throw new ProxyConfigurationException(filtering
                ? $"{GitFilterFeature.FeatureName} needs {TargetVariable}, the PID start.sh mounted its exports for"
                : $"Protect:Paths needs {TargetVariable}, the PID start.sh protected them for");
        }
        return pid;
    }
}
