namespace Pen.Proxy.GitFilter.Fuse;

/// <summary>
/// A pair of buffers from <see cref="FuseBufferPool"/>: one a request is read into and one its reply is built in,
/// held from the read until the reply is written.
/// </summary>
/// <remarks>
/// The arrays aren't cleared between requests, and may hold an earlier request's or reply's bytes, another export's
/// included. So only <see cref="Received"/> is ever read as the request, and a reply sends only the bytes written for
/// it. Whoever holds the pair reads its <see cref="Generation"/> as it gets it, and gives it back once with
/// <see cref="Return"/> and that generation, after which nothing keeps a reference to either array or a slice of one.
/// </remarks>
internal sealed class FuseBuffers
{
    /// <summary>Allocates a pair for <paramref name="pool"/>, which hands it out.</summary>
    internal FuseBuffers(FuseBufferPool pool)
    {
        Pool = pool;
        // Uninitialized: nothing is read from them that wasn't written for the request at hand.
        Request = GC.AllocateUninitializedArray<byte>(FuseServer.RequestBufferSize);
        Reply = GC.AllocateUninitializedArray<byte>(FuseServer.ReplyBufferSize);
    }

    /// <summary>Gets the buffer a request is read into: the largest write and room for its headers.</summary>
    public byte[] Request { get; }

    /// <summary>Gets the buffer a read's or listing's reply is built in: the largest read and its header.</summary>
    public byte[] Reply { get; }

    /// <summary>Gets or sets how many bytes of <see cref="Request"/> the request read into it has; 0 while it's in
    /// the pool.</summary>
    public int RequestLength { get; set; }

    /// <summary>Gets the request read into it.</summary>
    public Memory<byte> Received => Request.AsMemory(0, RequestLength);

    /// <summary>Gets which hand-out of the pair this is. It changes only when the pool hands the pair out again, so it
    /// stays what its holder read for as long as the holder has it.</summary>
    /// <remarks>Set under the pool's lock; the holder reads it after the hand-off that gave it the pair.</remarks>
    public int Generation { get; private set; }

    /// <summary>Gets the pool it belongs to.</summary>
    internal FuseBufferPool Pool { get; }

    /// <summary>Gets or sets whether it's out of the pool; under the pool's lock.</summary>
    internal bool IsRented { get; set; }

    /// <summary>Gives it back to its pool, which may hand it on at once to a read waiting for buffers.</summary>
    /// <param name="generation">Its <see cref="Generation"/> when the caller got it.</param>
    /// <exception cref="InvalidOperationException">It isn't out of the pool, or was handed out again since the caller
    /// got it.</exception>
    public void Return(int generation) => Pool.Return(this, generation);

    /// <summary>Marks it out of the pool for a new holder: under the pool's lock, or for a new pair before the pool
    /// lets go of it.</summary>
    internal void HandOut()
    {
        IsRented = true;
        Generation = unchecked(Generation + 1);
    }
}
