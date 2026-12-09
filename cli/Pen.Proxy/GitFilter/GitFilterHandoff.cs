using System.Globalization;
using Pen.Proxy.Configuration;

namespace Pen.Proxy.GitFilter;

/// <summary>What start.sh hands pen-proxy for the git filter: the export it mounts (<see cref="MountVariable"/>)
/// and the descriptor of the FUSE connection it mounted it with (<see cref="DescriptorVariable"/>), in the
/// environment.</summary>
/// <remarks>
/// pen sets the mount target for start.sh and writes the exports to proxy.json, so the two must agree: the target is
/// one export's root, and no export goes unmounted. <c>pen-proxy check</c> checks that before start.sh mounts
/// anything, and the server again at start.
/// </remarks>
internal static class GitFilterHandoff
{
    /// <summary>The environment variable naming the mount target, an export's root.</summary>
    public const string MountVariable = "PEN_PROXY_MOUNT";

    /// <summary>The environment variable naming the descriptor start.sh opened /dev/fuse on.</summary>
    public const string DescriptorVariable = "PEN_PROXY_FUSE_FD";

    /// <summary>Checks that the mount target is what proxy.json serves: with the git filter, the root of its one
    /// export; without it, unset.</summary>
    /// <param name="configPath">proxy.json's path, for messages.</param>
    /// <param name="options">The options loaded from it.</param>
    /// <param name="mount">The value of <see cref="MountVariable"/>, or null when it's unset or empty.</param>
    /// <exception cref="ProxyConfigurationException">They don't agree.</exception>
    public static void CheckMount(string configPath, ProxyOptions options, string? mount)
    {
        if (!options.Features.Contains(GitFilterFeature.FeatureName))
        {
            if (mount is not null)
            {
                throw new ProxyConfigurationException(
                    $"{MountVariable} is set, but {configPath} doesn't run {GitFilterFeature.FeatureName}");
            }
            return;
        }

        if (mount is null)
        {
            throw new ProxyConfigurationException(
                $"{GitFilterFeature.FeatureName} needs {MountVariable}, the export start.sh mounts");
        }
        var exports = options.GitFilter.Exports;
        if (!exports.Any(export => export.Root == mount))
        {
            throw new ProxyConfigurationException(
                $"the mount target {mount} isn't one of the exports in {configPath} (GitFilter:Exports)");
        }
        for (var i = 0; i < exports.Count; i++)
        {
            if (exports[i].Root != mount)
            {
                throw new ProxyConfigurationException(
                    $"GitFilter:Exports:{i} in {configPath} ({exports[i].Root}) isn't mounted: start.sh mounts " +
                    $"{mount} alone");
            }
        }
    }

    /// <summary>Checks that each export's root is a directory here, not a symlink, as the server needs to serve it.
    /// </summary>
    /// <param name="options">The options loaded from proxy.json.</param>
    /// <exception cref="ProxyConfigurationException">One isn't.</exception>
    public static void CheckExportRoots(ProxyOptions options)
    {
        foreach (var export in options.GitFilter.Exports)
        {
            var root = new DirectoryInfo(export.Root!);
            if (!root.Exists || root.LinkTarget is not null)
            {
                throw new ProxyConfigurationException(
                    $"the export {export.Root} isn't a directory in pen-proxy's container (a symlink isn't served)");
            }
        }
    }

    /// <summary>Reads the descriptor start.sh handed over.</summary>
    /// <param name="options">The options loaded from proxy.json.</param>
    /// <param name="text">The value of <see cref="DescriptorVariable"/>, or null when it's unset or empty.</param>
    /// <returns>The descriptor, or null when the git filter doesn't run.</returns>
    /// <exception cref="ProxyConfigurationException">It's missing for the git filter, set without it, or isn't a
    /// descriptor above standard error's.</exception>
    public static int? ReadDescriptor(ProxyOptions options, string? text)
    {
        if (!options.Features.Contains(GitFilterFeature.FeatureName))
        {
            if (text is not null)
            {
                throw new ProxyConfigurationException(
                    $"{DescriptorVariable} is set, but pen-proxy doesn't run {GitFilterFeature.FeatureName}");
            }
            return null;
        }

        if (text is null)
        {
            throw new ProxyConfigurationException(
                $"{GitFilterFeature.FeatureName} needs {DescriptorVariable}, the descriptor start.sh mounted it with");
        }
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var descriptor)
            || descriptor < 3
            || text != descriptor.ToString(CultureInfo.InvariantCulture))
        {
            throw new ProxyConfigurationException($"{DescriptorVariable} must be a descriptor above 2");
        }
        return descriptor;
    }
}
