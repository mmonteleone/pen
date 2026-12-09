namespace Pen.Proxy.GitFilter.Fuse;

/// <summary>A FUSE connection's device: requests read whole, one per read, and replies written whole.</summary>
/// <remarks>
/// /dev/fuse in the container, and an in-memory channel in tests. Several readers may read at once, each getting its
/// own request, and replies may be written in any order from any thread.
/// </remarks>
internal interface IFuseChannel
{
    /// <summary>Reads the next request.</summary>
    /// <param name="buffer">Where it goes: at least the size the INIT reply's max_write calls for.</param>
    /// <param name="cancellationToken">Cancelled when the server stops.</param>
    /// <returns>The request's length in bytes, or 0 once the file system is unmounted and nothing more comes.
    /// </returns>
    /// <exception cref="IOException">The connection failed.</exception>
    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken);

    /// <summary>Writes a reply.</summary>
    /// <param name="reply">The whole reply, its header included.</param>
    /// <returns>
    /// False if the kernel no longer waits for it: the request was interrupted or its caller went away, so whatever
    /// the reply handed out never reached the kernel.
    /// </returns>
    /// <exception cref="IOException">The connection failed.</exception>
    public ValueTask<bool> WriteAsync(ReadOnlyMemory<byte> reply);
}
