using Pen.Proxy.Control;
using Pen.Proxy.Egress;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Watching;

namespace Pen.Proxy.Hosting;

/// <summary>The features this build of pen-proxy can run.</summary>
internal static class ProxyFeatures
{
    /// <summary>Gets every feature, by name.</summary>
    /// <remarks>
    /// Each feature adds one entry here naming its single registration extension (<c>AddEgressProxy</c>,
    /// <c>AddControlChannel</c>, <c>AddTreeWatcher</c> and <c>AddGitFilter</c>) and the readiness components it
    /// reports. The registration adds the feature's services and its
    /// <see cref="ProxyService"/>s; proxy.json chooses which run.
    /// </remarks>
    public static IReadOnlyList<ProxyFeature> All { get; } =
        [ControlChannel.Feature, EgressProxy.Feature, TreeWatcher.Feature, GitFilterFeature.Feature];
}
