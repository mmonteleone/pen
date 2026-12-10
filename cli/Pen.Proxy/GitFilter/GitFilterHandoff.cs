using System.Globalization;
using System.Text;
using Pen.Proxy.Configuration;

namespace Pen.Proxy.GitFilter;

/// <summary>What start.sh and pen-proxy pass each other for the git filter: the mount targets <c>pen-proxy check</c>
/// gives start.sh (<see cref="FormatMountTargets"/>), and, in the environment, the descriptors of the FUSE
/// connections start.sh mounted them with (<see cref="DescriptorsVariable"/>) and the process it mounted them for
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

    /// <summary>The environment variable naming the PID whose mount namespace start.sh mounted the exports in.
    /// </summary>
    public const string TargetVariable = "PEN_PROXY_TARGET";

    /// <summary>The slot in <see cref="DescriptorsVariable"/> of an export start.sh didn't mount: pen-mount found no
    /// directory at its root, reached with no symlink on the way, in pen-proxy's container.</summary>
    public const string NotMounted = "-";

    /// <summary>Formats the mount targets <c>pen-proxy check</c> gives start.sh: each export's root, a line each, in
    /// proxy.json's order.</summary>
    /// <param name="options">The options loaded from proxy.json, whose export roots hold no control character.
    /// </param>
    /// <returns>The lines, or empty without the git filter.</returns>
    public static string FormatMountTargets(ProxyOptions options)
    {
        if (!options.Features.Contains(GitFilterFeature.FeatureName))
            return "";
        var targets = new StringBuilder();
        foreach (var export in options.GitFilter.Exports)
            targets.Append(export.Root).Append('\n');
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

    /// <summary>Reads the PID start.sh mounted the exports for.</summary>
    /// <param name="options">The options loaded from proxy.json.</param>
    /// <param name="text">The value of <see cref="TargetVariable"/>, or null when it's unset or empty.</param>
    /// <returns>The PID, or null when the git filter doesn't run.</returns>
    /// <exception cref="ProxyConfigurationException">The git filter runs, and it's missing or isn't a PID.
    /// </exception>
    public static int? ReadTarget(ProxyOptions options, string? text)
    {
        if (!options.Features.Contains(GitFilterFeature.FeatureName))
            return null;
        if (text is null
            || !int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            || pid < 1
            || text != pid.ToString(CultureInfo.InvariantCulture))
        {
            throw new ProxyConfigurationException(
                $"{GitFilterFeature.FeatureName} needs {TargetVariable}, the PID start.sh mounted its exports for");
        }
        return pid;
    }
}
