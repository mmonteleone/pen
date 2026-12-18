using System.Text;
using Pen.Proxy.Configuration;
using Pen.Proxy.GitFilter;

namespace Pen.Proxy.Hosting;

/// <summary>What <c>pen-proxy check</c> gives start.sh to mount in the target's mount namespace, a line each: first
/// each path it protects (<see cref="ProtectOptions"/>), in proxy.json's order, a directory to bind over itself after
/// <see cref="SelfBindPrefix"/> and a file or directory to make read-only after <see cref="ReadOnlyPrefix"/>; then the
/// git filter's exports (<see cref="GitFilterHandoff.FormatMountTargets"/>).</summary>
/// <remarks>Protected paths come first: a directory bound over itself carries the mounts inside it along, so the
/// filter must go over what's inside it afterwards, never before. No path holds a control character.</remarks>
internal static class MountTargets
{
    /// <summary>What starts the line of a directory start.sh binds over itself.</summary>
    public const string SelfBindPrefix = "self-bind:";

    /// <summary>What starts the line of a file or directory start.sh makes read-only.</summary>
    /// <remarks>Not <see cref="GitFilterHandoff.ReadOnlyPrefix"/>, "read-only:", which starts a read-only export's
    /// line, which start.sh mounts the git filter at.</remarks>
    public const string ReadOnlyPrefix = "protect:";

    /// <summary>Formats the lines.</summary>
    /// <param name="options">The options loaded from proxy.json.</param>
    /// <returns>The lines, or empty where nothing is protected and the git filter doesn't run.</returns>
    public static string Format(ProxyOptions options)
    {
        var targets = new StringBuilder();
        foreach (var path in options.Protect.Paths)
        {
            targets.Append(path.Kind is ProtectedPathKind.SelfBind ? SelfBindPrefix : ReadOnlyPrefix)
                .Append(path.Path).Append('\n');
        }
        return targets.Append(GitFilterHandoff.FormatMountTargets(options)).ToString();
    }
}
