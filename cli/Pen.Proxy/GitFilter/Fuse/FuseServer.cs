using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Pen.Proxy.Configuration;
using Pen.Proxy.Events;
using Pen.Shared.Control;

namespace Pen.Proxy.GitFilter.Fuse;

/// <summary>
/// Serves one export over one FUSE connection: reads the kernel's requests from the channel, answers each from the
/// export (in FuseServer.Requests.cs), and publishes what its rules refuse.
/// </summary>
/// <remarks>
/// <para>
/// A fixed number of workers (<see cref="GitFilterOptions.MaxConcurrentRequests"/>) each read a request and answer it
/// before reading the next, so requests are served concurrently, in no particular order. The channel reads each
/// request into a pair of buffers from the pool every export shares (<see cref="FuseBufferPool"/>), and the worker
/// gives them back once it has answered, so buffer memory is bounded by the pool, not the exports or their workers,
/// and a request read while every pair is out waits for one. Each request's failure is its own: a request the export
/// can't serve gets an errno, and an unexpected exception gets EIO and a log line. Only the channel failing ends the
/// server; the file system being unmounted, or the stop being asked for, ends it normally once each worker has
/// answered the request it holds, and the files still open are closed.
/// </para>
/// <para>
/// A worker, and its pair, is held for as long as its request takes, a lookup waiting out the snapshots' patience
/// (<see cref="GitFilterOptions.SnapshotPatience"/>) on a file that doesn't look whole included. Each mount has its
/// own server, which holds a pair for each worker at most, so an agent that keeps such files half-written stalls its
/// own mount, and another only while that one's requests hold every pair, each lookup for no longer than the
/// patience.
/// </para>
/// <para>
/// The connection is negotiated with INIT before anything else, at protocol 7.31 at most, with a 64-byte reply and
/// <see cref="WantedFlags"/>: asynchronous and parallel requests, large writes, as many pages to a request as the
/// largest write takes, and dropping cached pages when a file's modification time changes. Not the write-back cache,
/// so each write reaches the server and a refused one fails at write(); not READDIRPLUS, whose entries the kernel
/// would count as lookups of names it never looked up; not O_TRUNC at open, so truncation comes as a checked SETATTR;
/// and no locks, ACLs or exports. Names and attributes are valid for no time, so the kernel asks again for each path
/// it uses and sees the host's changes and each snapshot's new version. Attributes name the caller as the owner, as
/// Git's safe.directory check wants.
/// </para>
/// <para>
/// Every reply that hands out a node counts as a lookup the kernel later gives back with FORGET: LOOKUP's (counted by
/// <see cref="ExportFileSystem.LookupAsync"/>) and CREATE's, MKNOD's, MKDIR's, SYMLINK's and LINK's (counted with
/// <see cref="ExportFileSystem.CountReference"/>). One the kernel didn't get is given back at once, and an open whose
/// reply it didn't get is closed.
/// </para>
/// </remarks>
internal sealed partial class FuseServer
{
    /// <summary>The INIT flags pen-proxy takes when the kernel offers them.</summary>
    public const uint WantedFlags = AsyncRead | BigWrites | AutoInvalData | ParallelDirOps | MaxPagesFlag;

    /// <summary>The most bytes a write request carries, which the INIT reply tells the kernel.</summary>
    public const int MaxWrite = ExportFileSystem.MaxWriteCount;

    /// <summary>The size of each request buffer: the largest write and room for its headers.</summary>
    public const int RequestBufferSize = MaxWrite + 4096;

    /// <summary>The block size reported for files and the file system.</summary>
    internal const int BlockSize = 4096;

    /// <summary>How many pages a kernel that can't be told (protocol 7.27 and older) puts in a request at most.
    /// </summary>
    private const int DefaultMaxPages = 32;

    private const uint AsyncRead = 1u << 0;
    private const uint BigWrites = 1u << 5;
    private const uint AutoInvalData = 1u << 12;
    private const uint ParallelDirOps = 1u << 18;
    private const uint MaxPagesFlag = 1u << 22;

    private const ushort MaxBackground = 64;
    private const ushort CongestionThreshold = 48;

    private static readonly int InHeaderSize = Unsafe.SizeOf<FuseLayout.InHeader>();
    private static readonly int OutHeaderSize = Unsafe.SizeOf<FuseLayout.OutHeader>();

    /// <summary>
    /// Gets the most bytes a READ the kernel sends can ask for, each of which the server answers in full but at the
    /// end of the file, as the kernel takes a short reply for the end.
    /// </summary>
    /// <remarks>
    /// The kernel puts at most max_pages pages in a request. Told <see cref="MaxWrite"/>'s worth in the INIT reply,
    /// it asks for no more than that; a kernel too old to be told uses its default, which on a kernel with 64 KiB
    /// pages is more.
    /// </remarks>
    public static int MaxRead { get; } = Math.Max(MaxWrite, DefaultMaxPages * Environment.SystemPageSize);

    /// <summary>Gets the size of each reply buffer: the largest read or listing, and its header.</summary>
    internal static int ReplyBufferSize => OutHeaderSize + MaxRead;

    private readonly IFuseChannel _channel;
    private readonly ExportFileSystem _export;
    private readonly EventPublisher _events;
    private readonly TimeProvider _time;
    private readonly ILogger<FuseServer> _logger;
    private readonly int _workers;
    private readonly TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _isInitialized;

    /// <summary>Creates the server for one connection.</summary>
    /// <param name="channel">The connection's device.</param>
    /// <param name="export">The export it serves.</param>
    /// <param name="options">How many requests to serve at once and files to keep open.</param>
    /// <param name="events">Where refusals are published.</param>
    /// <param name="time">The clock for refusals' times and SETATTR's "now".</param>
    /// <param name="logger">Where unexpected failures are logged.</param>
    public FuseServer(
        IFuseChannel channel,
        ExportFileSystem export,
        GitFilterOptions options,
        EventPublisher events,
        TimeProvider time,
        ILogger<FuseServer> logger)
    {
        _channel = channel;
        _export = export;
        _events = events;
        _time = time;
        _logger = logger;
        _workers = options.MaxConcurrentRequests;
        Files = new FuseOpenFiles(options.MaxOpenFiles);
    }

    /// <summary>Gets the files the kernel has open.</summary>
    public FuseOpenFiles Files { get; }

    /// <summary>Gets a task that completes once the connection is negotiated (INIT is answered), from when the
    /// mount serves.</summary>
    public Task Initialized => _initialized.Task;

    /// <summary>Serves requests until the file system is unmounted or the stop is asked for.</summary>
    /// <param name="stoppingToken">Cancelled to stop: each worker answers the request it holds, then returns.</param>
    /// <returns>A task that ends once every worker has.</returns>
    /// <exception cref="IOException">The channel failed; the other workers stop too.</exception>
    public async Task RunAsync(CancellationToken stoppingToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var workers = new Task[_workers];
        for (var i = 0; i < workers.Length; i++)
            workers[i] = Task.Run(() => WorkAsync(stop), CancellationToken.None);
        try
        {
            await Task.WhenAll(workers);
        }
        finally
        {
            foreach (var open in Files.RemoveAll())
                CloseFile(open);
        }
    }

    /// <summary>Reads and answers requests, one at a time, each in the buffers the channel read it into.</summary>
    /// <remarks>
    /// The buffers go back to the pool once the request is answered (its reply written, or its failure thrown), when
    /// nothing from the answer holds them any more, and the worker holds none while it waits for the next request.
    /// </remarks>
    private async Task WorkAsync(CancellationTokenSource stop)
    {
        try
        {
            while (true)
            {
                FuseBuffers? buffers;
                try
                {
                    buffers = await _channel.ReadAsync(stop.Token);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }

                if (buffers is null)
                    return;
                var generation = buffers.Generation;
                try
                {
                    await HandleAsync(buffers.Received, buffers.Reply);
                }
                finally
                {
                    buffers.Return(generation);
                }
            }
        }
        catch (ChannelFailedException failed)
        {
            await stop.CancelAsync();
            ExceptionDispatchInfo.Throw(failed.Failure);
        }
        catch
        {
            await stop.CancelAsync();
            throw;
        }
    }

    /// <summary>Answers one request.</summary>
    /// <param name="request">The request, as read: exactly its bytes.</param>
    /// <param name="reply">The request's reply buffer, <see cref="ReplyBufferSize"/> bytes, for reads and listings,
    /// holding whatever an earlier reply left: a reply sends only the bytes written for it.</param>
    /// <exception cref="ChannelFailedException">The channel failed.</exception>
    /// <exception cref="IOException">The request isn't one the kernel would send: the connection is broken.</exception>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask HandleAsync(Memory<byte> request, Memory<byte> reply)
    {
        if (request.Length < InHeaderSize)
            throw new IOException($"a FUSE request of {request.Length} bytes is shorter than its header");
        var header = MemoryMarshal.Read<FuseLayout.InHeader>(request.Span);
        if (header.Length != request.Length)
            throw new IOException($"a FUSE request of {request.Length} bytes says it has {header.Length}");

        var opcode = (FuseOpcode)header.Opcode;
        try
        {
            await DispatchAsync(header, request[InHeaderSize..], reply);
        }
        catch (Exception exception) when (exception is not ChannelFailedException)
        {
            LogRequestFailed(_logger, opcode, exception);
            if (HasReply(opcode))
                await ReplyErrorAsync(header.Unique, LinuxErrno.EIO);
        }
    }

    /// <summary>Tells whether the kernel waits for a reply to a request.</summary>
    private static bool HasReply(FuseOpcode opcode) =>
        opcode is not (FuseOpcode.Forget or FuseOpcode.BatchForget or FuseOpcode.Interrupt or FuseOpcode.NotifyReply);

    /// <summary>Answers INIT: the protocol version, the flags taken from those offered, and the limits.</summary>
    /// <param name="input">What the kernel offers.</param>
    /// <param name="reply">The reply, when the result is 0.</param>
    /// <returns>0, or the errno to refuse with: EPROTO for a version pen-proxy doesn't speak.</returns>
    /// <remarks>
    /// A kernel with a newer major version gets only the major version pen-proxy speaks, and sends INIT again with it;
    /// the connection isn't up until that one is answered.
    /// </remarks>
    internal static int Negotiate(in FuseLayout.InitIn input, out FuseLayout.InitOut reply)
    {
        reply = default;
        if (input.Major > FuseLayout.KernelMajor)
        {
            reply.Major = FuseLayout.KernelMajor;
            return 0;
        }

        if (input.Major < FuseLayout.KernelMajor || input.Minor < FuseLayout.MinMinor)
            return LinuxErrno.EPROTO;

        reply.Major = FuseLayout.KernelMajor;
        reply.Minor = Math.Min(input.Minor, FuseLayout.MaxMinor);
        reply.MaxReadahead = input.MaxReadahead;
        reply.Flags = input.Flags & WantedFlags;
        reply.MaxBackground = MaxBackground;
        reply.CongestionThreshold = CongestionThreshold;
        reply.MaxWrite = MaxWrite;
        reply.TimeGran = 1;
        reply.MaxPages = (ushort)Math.Max(1, MaxWrite / Environment.SystemPageSize);
        return 0;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private async ValueTask InitAsync(FuseLayout.InHeader header, ReadOnlyMemory<byte> body)
    {
        if (_isInitialized || !TryRead<FuseLayout.InitIn>(body.Span, out var input))
        {
            await ReplyErrorAsync(header.Unique, LinuxErrno.EPROTO);
            return;
        }

        var errno = Negotiate(input, out var reply);
        if (errno != 0)
        {
            LogInitRefused(_logger, input.Major, input.Minor);
            await ReplyErrorAsync(header.Unique, errno);
            return;
        }

        // The kernel sends the next requests as soon as it has the reply, so the server is ready before it goes. A
        // newer major version is answered with pen-proxy's alone, and INIT comes again.
        if (input.Major != FuseLayout.KernelMajor)
        {
            await ReplyAsync(header.Unique, reply);
            return;
        }
        _isInitialized = true;
        if (await ReplyAsync(header.Unique, reply))
            _initialized.TrySetResult();
    }

    /// <summary>Publishes a refusal the export reports.</summary>
    /// <param name="operation">What the agent asked for.</param>
    /// <param name="refusal">Why it was refused, or null for one Git meets routinely, which isn't published.</param>
    private void Publish(GitChange operation, FsRefusal? refusal)
    {
        if (refusal is null)
            return;
        _events.Publish(new GitChangeRefused(_time.GetUtcNow(), _export.Root, operation, refusal.Path, refusal.Reason));
    }

    /// <summary>Reads a request's fixed part.</summary>
    /// <returns>False if the body is too short for it.</returns>
    private static bool TryRead<T>(ReadOnlySpan<byte> body, out T value)
        where T : struct
    {
        if (body.Length < Unsafe.SizeOf<T>())
        {
            value = default;
            return false;
        }

        value = MemoryMarshal.Read<T>(body);
        return true;
    }

    /// <summary>Replies with an errno and no body.</summary>
    /// <param name="unique">The request's unique number.</param>
    /// <param name="errno">The positive errno, or 0 for success with no body.</param>
    /// <returns>Whether the kernel took the reply.</returns>
    private async ValueTask<bool> ReplyErrorAsync(ulong unique, int errno)
    {
        var reply = ArrayPool<byte>.Shared.Rent(OutHeaderSize);
        try
        {
            WriteHeader(reply, OutHeaderSize, -errno, unique);
            return await SendAsync(reply.AsMemory(0, OutHeaderSize));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reply);
        }
    }

    /// <summary>Replies with success and a fixed body.</summary>
    /// <returns>Whether the kernel took the reply.</returns>
    private async ValueTask<bool> ReplyAsync<T>(ulong unique, T body)
        where T : struct
    {
        var length = OutHeaderSize + Unsafe.SizeOf<T>();
        var reply = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            WriteHeader(reply, length, 0, unique);
            MemoryMarshal.Write(reply.AsSpan(OutHeaderSize), in body);
            return await SendAsync(reply.AsMemory(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reply);
        }
    }

    /// <summary>Replies with success and two fixed bodies, one after the other (CREATE's entry and open file).
    /// </summary>
    /// <returns>Whether the kernel took the reply.</returns>
    private async ValueTask<bool> ReplyAsync<T1, T2>(ulong unique, T1 first, T2 second)
        where T1 : struct
        where T2 : struct
    {
        var firstSize = Unsafe.SizeOf<T1>();
        var length = OutHeaderSize + firstSize + Unsafe.SizeOf<T2>();
        var reply = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            WriteHeader(reply, length, 0, unique);
            MemoryMarshal.Write(reply.AsSpan(OutHeaderSize), in first);
            MemoryMarshal.Write(reply.AsSpan(OutHeaderSize + firstSize), in second);
            return await SendAsync(reply.AsMemory(0, length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(reply);
        }
    }

    /// <summary>Writes a reply's header in front of a body already in place after it.</summary>
    private static void WriteHeader(Span<byte> reply, int length, int error, ulong unique)
    {
        var header = new FuseLayout.OutHeader { Length = (uint)length, Error = error, Unique = unique };
        MemoryMarshal.Write(reply, in header);
    }

    /// <summary>Writes a whole reply to the channel.</summary>
    /// <returns>Whether the kernel took it.</returns>
    /// <exception cref="ChannelFailedException">The channel failed.</exception>
    private async ValueTask<bool> SendAsync(ReadOnlyMemory<byte> reply)
    {
        try
        {
            return await _channel.WriteAsync(reply);
        }
        catch (IOException failure)
        {
            throw new ChannelFailedException(failure);
        }
    }

    [LoggerMessage(EventId = 60, Level = LogLevel.Error, Message = "a FUSE {Opcode} request failed")]
    private static partial void LogRequestFailed(ILogger logger, FuseOpcode opcode, Exception exception);

    [LoggerMessage(EventId = 61, Level = LogLevel.Error,
        Message = "refused FUSE protocol {Major}.{Minor}: pen-proxy speaks 7.23 to 7.31")]
    private static partial void LogInitRefused(ILogger logger, uint major, uint minor);

    /// <summary>The channel failed while a reply was written, which ends the server.</summary>
    /// <param name="failure">The channel's exception.</param>
    private sealed class ChannelFailedException(IOException failure) : Exception(failure.Message, failure)
    {
        /// <summary>Gets the channel's exception.</summary>
        public IOException Failure { get; } = failure;
    }
}
