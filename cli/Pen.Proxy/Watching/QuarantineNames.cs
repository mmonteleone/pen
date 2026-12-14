using System.Security.Cryptography;

namespace Pen.Proxy.Watching;

/// <summary>Names each <c>.git</c> the watcher moves aside (<see cref="TreeRules.QuarantineName"/>), with a suffix no
/// one can guess from the names it gave before, so the agent can't take the next one first.</summary>
/// <param name="nextSuffix">Gives each suffix.</param>
internal sealed class QuarantineNames(Func<ulong> nextSuffix)
{
    /// <summary>Creates names whose suffixes come from the system's cryptographic random number generator.</summary>
    public static QuarantineNames Random() => new(static () =>
    {
        Span<byte> bytes = stackalloc byte[sizeof(ulong)];
        RandomNumberGenerator.Fill(bytes);
        return BitConverter.ToUInt64(bytes);
    });

    /// <summary>Gets a name, never given before but for chance, to move the <c>.git</c> named
    /// <paramref name="name"/> to in its directory.</summary>
    public byte[] For(ReadOnlySpan<byte> name) => TreeRules.QuarantineName(name, nextSuffix());
}
