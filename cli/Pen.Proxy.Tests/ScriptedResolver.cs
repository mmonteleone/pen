using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Pen.Proxy.Egress;

namespace Pen.Proxy.Tests;

/// <summary>A resolver that answers from a script: each name resolves to its addresses, fails, or never answers.
/// </summary>
/// <remarks>A name with no script doesn't resolve.</remarks>
internal sealed class ScriptedResolver : IHostResolver
{
    private readonly ConcurrentDictionary<string, Func<CancellationToken, Task<IPAddress[]>>> _script =
        new(StringComparer.Ordinal);

    /// <summary>Gets the names asked for, in order.</summary>
    public ConcurrentQueue<string> Asked { get; } = new();

    /// <summary>Resolves <paramref name="name"/> to <paramref name="addresses"/>, none for an empty answer.</summary>
    public void Answer(string name, params string[] addresses)
    {
        IPAddress[] parsed = [.. addresses.Select(IPAddress.Parse)];
        _script[name] = _ => Task.FromResult(parsed);
    }

    /// <summary>Makes <paramref name="name"/> never answer, until the lookup is cancelled.</summary>
    public void Hang(string name) =>
        _script[name] = async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return [];
        };

    public async ValueTask<IPAddress[]> ResolveAsync(string name, CancellationToken cancellationToken)
    {
        Asked.Enqueue(name);
        if (!_script.TryGetValue(name, out var answer))
            throw new SocketException((int)SocketError.HostNotFound);
        return await answer(cancellationToken);
    }
}
