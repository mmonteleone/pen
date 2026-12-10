using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Pen.Proxy.Hosting;

namespace Pen.Proxy.GitFilter;

/// <summary>The git filter feature: serves each export start.sh mounted over FUSE in the target's mount namespace,
/// refusing the changes its rules don't allow as they're made.</summary>
internal static class GitFilterFeature
{
    /// <summary>The name proxy.json's <c>Features</c> list and start.sh's <c>PEN_PROXY_FEATURES</c> use.</summary>
    public const string FeatureName = "git-filter";

    /// <summary>The readiness component the git filter reports.</summary>
    public const string ComponentName = "git-filter";

    /// <summary>Gets the feature, for <see cref="ProxyFeatures"/>.</summary>
    public static ProxyFeature Feature { get; } =
        new(FeatureName, [ComponentName], static builder => builder.AddGitFilter());

    /// <summary>Adds the service that serves the mounts, and the file reads it decides on.</summary>
    /// <remarks>The mounts (<see cref="Fuse.FuseMounts"/>), their pins (<see cref="PinnedRoots"/>) and their target
    /// (<see cref="IMountTarget"/>) are the process's: pen-proxy's <c>Program</c> registers the ones start.sh handed
    /// over, and a test its own.</remarks>
    /// <param name="builder">The host builder.</param>
    /// <returns><paramref name="builder"/>.</returns>
    public static IHostApplicationBuilder AddGitFilter(this IHostApplicationBuilder builder)
    {
        builder.Services.TryAddSingleton<IGitDirFiles, GitDirFiles>();
        builder.Services.TryAddSingleton(PinnedRoots.None);
        builder.Services.AddHostedService<GitFilterService>();
        return builder;
    }
}
