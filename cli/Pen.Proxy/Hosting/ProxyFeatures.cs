using Pen.Proxy.Control;
using Pen.Proxy.Egress;

namespace Pen.Proxy.Hosting;

/// <summary>The features this build of pen-proxy can run.</summary>
internal static class ProxyFeatures
{
    /// <summary>Gets every feature, by name.</summary>
    /// <remarks>
    /// Each feature adds one entry here naming its single registration extension (today <c>AddEgressProxy</c> and
    /// <c>AddControlChannel</c>; the git filter adds <c>AddGitFilter</c> and <c>AddTreeWatcher</c>) and the
    /// readiness components it reports. The registration adds the feature's services and its
    /// <see cref="ProxyService"/>s; proxy.json chooses which run.
    /// </remarks>
    public static IReadOnlyList<ProxyFeature> All { get; } = [ControlChannel.Feature, EgressProxy.Feature];
}
