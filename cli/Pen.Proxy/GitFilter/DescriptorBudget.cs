using Pen.Proxy.Configuration;
using Pen.Proxy.Control;
using Pen.Proxy.Egress;

namespace Pen.Proxy.GitFilter;

/// <summary>The descriptors pen-proxy's settings let it hold at once, which must fit under its descriptor limit when
/// the git filter runs.</summary>
/// <remarks>
/// Past the limit, the git filter's opens and creates fail with EMFILE however far its own budgets are from full, so
/// pen-proxy refuses to start with budgets the limit can't hold. The egress proxy's and the control channel's
/// connections count too, since they draw on the same limit. Without the git filter nothing is checked: the others
/// only turn connections away when descriptors run out.
/// </remarks>
internal static class DescriptorBudget
{
    /// <summary>The descriptors allowed for everything no setting bounds: the standard streams, the runtime's own
    /// (epoll, signals, timers), the listeners, each export's /dev/fuse and git dir, the event log, and the
    /// watcher's inotify and eventfd, the 32 directories its walk keeps open and those it opens on the way.</summary>
    public const int Reserve = 256;

    /// <summary>Counts the descriptors the selected features may hold at once.</summary>
    /// <param name="options">The options loaded from proxy.json.</param>
    /// <returns>Each export's <see cref="GitFilterOptions.MaxOpenFiles"/> and
    /// <see cref="GitFilterOptions.MaxKeptDescriptors"/>, two for each egress connection (the client's and the
    /// upstream's), one for each control connection, and <see cref="Reserve"/>.</returns>
    public static long Required(ProxyOptions options)
    {
        long required = Reserve;
        if (options.Features.Contains(GitFilterFeature.FeatureName))
        {
            var gitFilter = options.GitFilter;
            required += (long)gitFilter.Exports.Count * ((long)gitFilter.MaxOpenFiles + gitFilter.MaxKeptDescriptors);
        }
        if (options.Features.Contains(EgressProxy.FeatureName))
            required += 2L * options.Egress.MaxConnections;
        if (options.Features.Contains(ControlChannel.FeatureName))
            required += options.Control.MaxConnections;
        return required;
    }

    /// <summary>Checks that what the settings let pen-proxy hold fits under <paramref name="limit"/>, when the git
    /// filter runs.</summary>
    /// <param name="configPath">proxy.json's path, for messages.</param>
    /// <param name="options">The options loaded from it.</param>
    /// <param name="limit">The soft limit on the process's open descriptors (RLIMIT_NOFILE), once raised.</param>
    /// <exception cref="ProxyConfigurationException">It doesn't fit.</exception>
    public static void Check(string configPath, ProxyOptions options, ulong limit)
    {
        if (!options.Features.Contains(GitFilterFeature.FeatureName))
            return;
        var required = Required(options);
        if ((ulong)required <= limit)
            return;
        throw new ProxyConfigurationException(
            $"its descriptor limit ({limit}) is below the {required} descriptors the settings in {configPath} may " +
            "hold: GitFilter:MaxOpenFiles and GitFilter:MaxKeptDescriptors for each export, two for each of " +
            $"Egress:MaxConnections, one for each of Control:MaxConnections, and {Reserve} for the rest; raise the " +
            "container's nofile limit or lower those settings");
    }
}
