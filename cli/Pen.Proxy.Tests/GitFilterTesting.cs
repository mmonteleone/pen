using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Events;
using Pen.Proxy.GitFilter;

namespace Pen.Proxy.Tests;

/// <summary>What the git filter's tests build exports with.</summary>
internal static class GitFilterTesting
{
    private static readonly ServiceProvider Services = new ServiceCollection().AddMetrics().BuildServiceProvider();

    /// <summary>Gets the host's git dir files.</summary>
    public static GitDirFiles Files { get; } = new();

    /// <summary>Makes a publisher whose events a test can subscribe to.</summary>
    public static EventPublisher NewEvents() =>
        new(Options.Create(new ProxyOptions()), new ProxyMetrics(Services.GetRequiredService<IMeterFactory>()));

    /// <summary>Opens an export with the host's files and a publisher no one reads.</summary>
    public static ExportFileSystem Open(
        string root, Policy policy, GitFilterOptions? options = null, TimeProvider? time = null) =>
        new(root, policy, options ?? new GitFilterOptions(), time ?? TimeProvider.System, Files, NewEvents());

    /// <summary>Makes the policy for a git dir on the host.</summary>
    public static Policy ForGitDir(string gitDir) => Policy.ForGitDir(Files, gitDir);
}
