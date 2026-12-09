using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;

namespace Pen.Proxy.Watching;

/// <summary>Reports a tree's changes through <see cref="FileSystemWatcher"/>, by their paths: FSEvents on macOS, where
/// pen-proxy's tests also run. pen-proxy itself runs on Linux, with <see cref="InotifyTreeNotifier"/>.</summary>
/// <remarks>
/// <para>It watches the whole tree on its own, and names entries as text, which on macOS's file systems names are.
/// What a directory made or moved in already holds gets no notification of its own; the watcher scans each new
/// directory for that.</para>
/// <para>Content changes are reported so a <c>.git</c> file rewritten to point elsewhere is checked again.</para>
/// <para>Each watch has a canary (<see cref="FileSystemTreeWatch"/>) in a directory of its own under
/// <see cref="WatcherOptions.CanaryDirectory"/>.</para>
/// </remarks>
/// <param name="options">Where the canaries go.</param>
internal sealed class FileSystemTreeNotifier(IOptions<ProxyOptions> options) : ITreeNotifier
{
    public ITreeWatch Watch(TreeRules rules, TreeNotices notices) =>
        FileSystemTreeWatch.Start(rules.Tree, options.Value.Watcher.CanaryDirectory, notices);
}
