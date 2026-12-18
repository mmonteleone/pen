using Microsoft.Extensions.DependencyInjection;
using Pen.Proxy.Configuration;

namespace Pen.Proxy.Protection;

/// <summary>The watch on the mounts start.sh made to protect paths in the target's mount namespace: it runs wherever
/// proxy.json names a path to protect, with the git filter or without it.</summary>
/// <remarks>
/// It's turned on by <c>Protect:Paths</c> rather than by a name in <c>Features</c>, as the event log is by its
/// directory: start.sh makes the mounts for whatever paths <c>pen-proxy check</c> gives it, so a feature that could be
/// left out would leave mounts made but unwatched.
/// </remarks>
internal static class ProtectWatch
{
    /// <summary>The readiness component the watch reports.</summary>
    public const string ComponentName = "protect";

    /// <summary>Tells whether <paramref name="options"/> name a path to protect.</summary>
    public static bool IsEnabled(ProxyOptions options) => options.Protect.Paths.Count > 0;

    /// <summary>Adds the watch.</summary>
    /// <remarks>Its target (<see cref="IProtectTarget"/>, one of its own, since a target's table is valid only until
    /// its next read and the git filter reads the same target's) is the process's: pen-proxy's <c>Program</c>
    /// registers the one start.sh handed over, and a test its own.</remarks>
    /// <param name="services">The host's services.</param>
    /// <returns><paramref name="services"/>.</returns>
    public static IServiceCollection AddProtectWatch(this IServiceCollection services)
    {
        services.AddHostedService<ProtectService>();
        return services;
    }
}
