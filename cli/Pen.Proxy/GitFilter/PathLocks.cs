namespace Pen.Proxy.GitFilter;

/// <summary>Per-path locks for changes to an export, striped over a fixed set of semaphores.</summary>
/// <remarks>
/// Paths share a stripe by hash, so a lock may also hold back changes to unrelated paths, never the reverse. Two or
/// three paths are taken in ascending stripe order, one global order, so callers taking overlapping sets can't
/// deadlock. The locks aren't reentrant: a holder must take every path it needs in one call. They're taken under
/// <see cref="ExportGate"/>, never before it; <see cref="ExportFileSystem"/> says which paths each operation takes.
/// </remarks>
internal sealed class PathLocks
{
    /// <summary>The number of stripes.</summary>
    public const int StripeCount = 64;

    private readonly SemaphoreSlim[] _stripes =
        [.. Enumerable.Range(0, StripeCount).Select(_ => new SemaphoreSlim(1, 1))];

    /// <summary>Takes one path's lock.</summary>
    /// <returns>The lock, released by disposing it once.</returns>
    public async ValueTask<Held> LockAsync(string path)
    {
        var stripe = _stripes[StripeOf(path)];
        await stripe.WaitAsync();
        return new Held(stripe, null, null);
    }

    /// <summary>Takes two paths' locks in the global order.</summary>
    /// <returns>The locks, released by disposing them once.</returns>
    public ValueTask<Held> LockAsync(string first, string second) => LockAsync(first, second, first);

    /// <summary>Takes three paths' locks in the global order.</summary>
    /// <returns>The locks, released by disposing them once.</returns>
    public async ValueTask<Held> LockAsync(string first, string second, string third)
    {
        var a = StripeOf(first);
        var b = StripeOf(second);
        var c = StripeOf(third);
        if (b < a)
            (a, b) = (b, a);
        if (c < b)
            (b, c) = (c, b);
        if (b < a)
            (a, b) = (b, a);

        var lowest = _stripes[a];
        var middle = b != a ? _stripes[b] : null;
        var highest = c != b ? _stripes[c] : null;
        await lowest.WaitAsync();
        if (middle is not null)
            await middle.WaitAsync();
        if (highest is not null)
            await highest.WaitAsync();
        return new Held(lowest, middle, highest);
    }

    /// <summary>Gets the stripe a path's lock is in.</summary>
    /// <returns>A number from 0 to <see cref="StripeCount"/> - 1, the same for a path throughout the run.</returns>
    public static int StripeOf(string path) =>
        (int)((uint)StringComparer.Ordinal.GetHashCode(path) % StripeCount);

    /// <summary>Locks taken together, released in reverse order when disposed.</summary>
    /// <remarks>Dispose it once: a copy disposed again would release locks someone else now holds.</remarks>
    internal readonly struct Held(SemaphoreSlim? first, SemaphoreSlim? second, SemaphoreSlim? third) : IDisposable
    {
        /// <summary>Releases the locks; nothing for a default instance.</summary>
        public void Dispose()
        {
            third?.Release();
            second?.Release();
            first?.Release();
        }
    }
}
