using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Hosting;

namespace Pen.Proxy.Watching;

/// <summary>The working-tree watcher feature: moves aside each <c>.git</c> planted in the tree, so Git on the host
/// never finds a repository the agent made.</summary>
internal static class TreeWatcher
{
    /// <summary>The name proxy.json's <c>Features</c> list uses.</summary>
    public const string FeatureName = "watcher";

    /// <summary>The readiness component the watcher reports.</summary>
    public const string ComponentName = "watcher";

    /// <summary>Gets the feature, for <see cref="ProxyFeatures"/>.</summary>
    public static ProxyFeature Feature { get; } =
        new(FeatureName, [ComponentName], static builder => builder.AddTreeWatcher());

    /// <summary>Adds the watcher and the notifications it reads.</summary>
    /// <param name="builder">The host builder.</param>
    /// <returns><paramref name="builder"/>.</returns>
    public static IHostApplicationBuilder AddTreeWatcher(this IHostApplicationBuilder builder)
    {
        // inotify where pen-proxy runs; FSEvents where its tests also do.
        if (OperatingSystem.IsLinux())
            builder.Services.AddSingleton<ITreeNotifier, InotifyTreeNotifier>();
        else
            builder.Services.AddSingleton<ITreeNotifier, FileSystemTreeNotifier>();
        builder.Services.AddSingleton(QuarantineNames.Random());
        builder.Services.TryAddSingleton(PinnedRoots.None);
        builder.Services.AddHostedService<WorkingTreeWatcher>();
        return builder;
    }
}
