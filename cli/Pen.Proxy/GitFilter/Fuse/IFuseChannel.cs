namespace Pen.Proxy.GitFilter.Fuse;

/// <summary>A FUSE connection's device: requests read whole, one per read, and replies written whole.</summary>
/// <remarks>
/// /dev/fuse in the container, and an in-memory channel in tests. Several readers may read at once, each getting its
/// own request, and replies may be written in any order from any thread. Each request is read into buffers from the
/// <see cref="FuseBufferPool"/> the channel was made with, taken only once a request is there to read, so a read that
/// waits holds none.
/// </remarks>
internal interface IFuseChannel
{
    /// <summary>Reads the next request.</summary>
    /// <param name="cancellationToken">Cancelled when the server stops.</param>
    /// <returns>
    /// The buffers the request was read into (<see cref="FuseBuffers.Received"/>), which the caller gives back once
    /// it has answered the request; or null once the file system is unmounted and nothing more comes.
    /// </returns>
    /// <exception cref="IOException">The connection failed.</exception>
    public ValueTask<FuseBuffers?> ReadAsync(CancellationToken cancellationToken);

    /// <summary>Writes a reply.</summary>
    /// <param name="reply">The whole reply, its header included.</param>
    /// <returns>
    /// False if the kernel no longer waits for it: the request was interrupted or its caller went away, so whatever
    /// the reply handed out never reached the kernel.
    /// </returns>
    /// <exception cref="IOException">The connection failed.</exception>
    public ValueTask<bool> WriteAsync(ReadOnlyMemory<byte> reply);
}
