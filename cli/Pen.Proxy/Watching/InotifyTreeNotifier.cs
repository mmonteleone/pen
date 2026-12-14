using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;

namespace Pen.Proxy.Watching;

/// <summary>Reports a tree's changes through Linux's inotify, where pen-proxy runs: an instance of its own for each
/// watch, read by a thread of its own (<see cref="InotifyTreeWatch"/>).</summary>
/// <remarks>
/// <para>Each directory is watched once the scanner enters it, so what a new directory already holds when it's
/// watched (a repository moved in whole, or one made at once inside a directory just made) gets no event of its own;
/// the watcher scans each new directory for that.</para>
/// <para>Events name entries by the bytes of their names, so a directory whose name isn't UTF-8 is watched like any
/// other.</para>
/// <para>Content changes are reported so a <c>.git</c> file rewritten to point elsewhere is checked again.</para>
/// <para>Each watch has a canary in a directory of its own under <see cref="WatcherOptions.CanaryDirectory"/>.</para>
/// </remarks>
/// <param name="options">Where the canaries go.</param>
/// <param name="time">The clock each read is stamped with.</param>
internal sealed class InotifyTreeNotifier(IOptions<ProxyOptions> options, TimeProvider time) : ITreeNotifier
{
    public ITreeWatch Watch(TreeRules rules, TreeNotices notices) =>
        InotifyTreeWatch.Start(rules, options.Value.Watcher.CanaryDirectory, notices, time);
}
