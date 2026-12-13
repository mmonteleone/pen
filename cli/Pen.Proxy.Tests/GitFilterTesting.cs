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
        string root, Policy policy, GitFilterOptions? options = null, TimeProvider? time = null)
    {
        options ??= new GitFilterOptions();
        return new(root, policy, options, time ?? TimeProvider.System, Files, NewEvents(), NewBudget(options));
    }

    /// <summary>Opens an export as <see cref="Open"/> does, as if its file system folded names, whatever the host's
    /// does, with the other spellings <paramref name="folding"/> makes.</summary>
    public static ExportFileSystem OpenFolding(string root, Policy policy, NameFolding folding)
    {
        var options = new GitFilterOptions();
        var fs = new ExportFileSystem(
            root, policy, options, TimeProvider.System, Files, NewEvents(), NewBudget(options))
        {
            FoldsNames = true,
        };
        fs.Names.Listed = folding.Unlisted;
        return fs;
    }

    /// <summary>Makes a snapshot budget of its own for one export, of <paramref name="options"/>' bytes or the
    /// default's.</summary>
    public static SnapshotBudget NewBudget(GitFilterOptions? options = null) =>
        new((options ?? new GitFilterOptions()).MaxSnapshotBytes);

    /// <summary>Makes the policy for a git dir on the host.</summary>
    public static Policy ForGitDir(string gitDir) => Policy.ForGitDir(Files, gitDir);
}
