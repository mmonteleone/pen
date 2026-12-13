using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Pen.Proxy.Configuration;
using Pen.Proxy.Events;
using Pen.Proxy.GitFilter;
using Pen.Proxy.GitFilter.Fuse;
using Pen.Shared.Control;

namespace Pen.Proxy.Tests;

/// <summary>A FUSE server for one export over an in-memory channel, and requests made as the kernel makes them.
/// </summary>
internal sealed class FuseTestSession : IAsyncDisposable
{
    /// <summary>The caller every request names unless it says otherwise.</summary>
    public const uint Uid = 1234;

    /// <summary>The caller's group.</summary>
    public const uint Gid = 5678;

    /// <summary>Every INIT flag offered.</summary>
    public const uint AllFlags = uint.MaxValue;

    private readonly CancellationTokenSource _stop = new();
    private readonly EventSubscription _events;
    private long _unique;

    private FuseTestSession(
        ExportFileSystem export, EventPublisher events, GitFilterOptions options, FuseBufferPool? pool)
    {
        Export = export;
        _events = events.Subscribe();
        Channel = new InMemoryFuseChannel(pool);
        Server = new FuseServer(Channel, export, options, events, TimeProvider.System, NullLogger<FuseServer>.Instance);
        Running = Server.RunAsync(_stop.Token);
    }

    public InMemoryFuseChannel Channel { get; }

    public ExportFileSystem Export { get; }

    public FuseServer Server { get; }

    /// <summary>Gets the server's run, which ends once the channel unmounts or fails.</summary>
    public Task Running { get; }

    /// <summary>Starts a server for a git dir on the host, without INIT.</summary>
    /// <param name="gitDir">The git dir.</param>
    /// <param name="options">The git filter's options, or null for the defaults.</param>
    /// <param name="files">What reads the git dir's files and tells its file system, or null for the host's.</param>
    /// <param name="pool">The buffers its channel reads requests into, shared with other sessions, or null for a
    /// pool of its own.</param>
    public static FuseTestSession StartUninitialized(
        string gitDir, GitFilterOptions? options = null, IGitDirFiles? files = null, FuseBufferPool? pool = null)
    {
        var events = GitFilterTesting.NewEvents();
        options ??= new GitFilterOptions();
        var export = new ExportFileSystem(
            gitDir,
            GitFilterTesting.ForGitDir(gitDir),
            options,
            TimeProvider.System,
            files ?? GitFilterTesting.Files,
            events,
            new SnapshotBudget(options.MaxSnapshotBytes));
        return new FuseTestSession(export, events, options, pool);
    }

    /// <summary>Starts a server for a git dir on the host, and negotiates protocol 7.31.</summary>
    public static async Task<FuseTestSession> StartAsync(
        string gitDir, GitFilterOptions? options = null, IGitDirFiles? files = null, FuseBufferPool? pool = null)
    {
        var session = StartUninitialized(gitDir, options, files, pool);
        var init = await session.InitAsync(7, 31, AllFlags);
        Assert.Equal(0, init.Error);
        return session;
    }

    public Task<FuseReply> InitAsync(uint major, uint minor, uint flags) =>
        SendAsync(FuseOpcode.Init, 0, Bytes(new FuseLayout.InitIn
        {
            Major = major,
            Minor = minor,
            MaxReadahead = 128 * 1024,
            Flags = flags,
        }));

    /// <summary>Gets the next request's unique number.</summary>
    public ulong NextUnique() => (ulong)Interlocked.Increment(ref _unique);

    /// <summary>Sends a request and waits for its reply.</summary>
    public Task<FuseReply> SendAsync(
        FuseOpcode opcode, ulong node, byte[] body, uint uid = Uid, uint gid = Gid, ulong unique = 0) =>
        SendRawAsync(Request(opcode, node, body, unique == 0 ? NextUnique() : unique, uid, gid));

    /// <summary>Sends a request as it is and waits for its reply.</summary>
    public async Task<FuseReply> SendRawAsync(byte[] request)
    {
        var reply = await Channel.Post(request).WaitAsync(TimeSpan.FromSeconds(30));
        var header = MemoryMarshal.Read<FuseLayout.OutHeader>(reply);
        return new FuseReply(header.Error, reply[Unsafe.SizeOf<FuseLayout.OutHeader>()..]);
    }

    /// <summary>Posts a request the kernel expects no reply to.</summary>
    public void Post(FuseOpcode opcode, ulong node, byte[] body) =>
        _ = Channel.Post(Request(opcode, node, body, NextUnique(), Uid, Gid));

    /// <summary>Builds a request: the header, then the body.</summary>
    public static byte[] Request(FuseOpcode opcode, ulong node, byte[] body, ulong unique, uint uid, uint gid)
    {
        var headerSize = Unsafe.SizeOf<FuseLayout.InHeader>();
        var request = new byte[headerSize + body.Length];
        var header = new FuseLayout.InHeader
        {
            Length = (uint)request.Length,
            Opcode = (uint)opcode,
            Unique = unique,
            NodeId = node,
            Uid = uid,
            Gid = gid,
            Pid = 42,
        };
        MemoryMarshal.Write(request, in header);
        body.CopyTo(request, headerSize);
        return request;
    }

    /// <summary>Gets a struct's bytes, followed by names, each ending in NUL, and any data.</summary>
    public static byte[] Bytes<T>(T value, params string[] names)
        where T : struct
    {
        var fixedPart = new byte[Unsafe.SizeOf<T>()];
        MemoryMarshal.Write(fixedPart, in value);
        return [.. fixedPart, .. Names(names)];
    }

    /// <summary>Gets names, each ending in NUL.</summary>
    public static byte[] Names(params string[] names) =>
        [.. names.SelectMany(name => Encoding.UTF8.GetBytes(name).Append((byte)0))];

    public Task<FuseReply> LookupAsync(ulong parent, string name, ulong unique = 0) =>
        SendAsync(FuseOpcode.Lookup, parent, Names(name), unique: unique);

    /// <summary>Looks a path up from the root, one name at a time.</summary>
    public async Task<ulong> IdOfAsync(string relative)
    {
        var id = NodeIds.RootId;
        foreach (var name in relative.Split('/'))
        {
            var found = await LookupAsync(id, name);
            Assert.Equal(0, found.Error);
            id = found.Read<FuseLayout.EntryOut>().NodeId;
        }
        return id;
    }

    public Task<FuseReply> OpenAsync(ulong id, uint flags, ulong unique = 0) =>
        SendAsync(FuseOpcode.Open, id, Bytes(new FuseLayout.OpenIn { Flags = flags }), unique: unique);

    /// <summary>Opens a file and gets its handle.</summary>
    public async Task<ulong> OpenHandleAsync(ulong id, uint flags)
    {
        var opened = await OpenAsync(id, flags);
        Assert.Equal(0, opened.Error);
        return opened.Read<FuseLayout.OpenOut>().Fh;
    }

    public Task<FuseReply> ReadAsync(ulong id, ulong handle, ulong offset, uint size) =>
        SendAsync(FuseOpcode.Read, id, Bytes(new FuseLayout.ReadIn { Fh = handle, Offset = offset, Size = size }));

    public Task<FuseReply> WriteAsync(ulong id, ulong handle, ulong offset, byte[] data) =>
        SendAsync(
            FuseOpcode.Write,
            id,
            [.. Bytes(new FuseLayout.WriteIn { Fh = handle, Offset = offset, Size = (uint)data.Length }), .. data]);

    public Task<FuseReply> GetAttrAsync(ulong id, ulong handle = 0) =>
        SendAsync(
            FuseOpcode.GetAttr,
            id,
            Bytes(new FuseLayout.GetAttrIn { Flags = handle == 0 ? 0 : FuseLayout.GetAttrFh, Fh = handle }));

    public Task<FuseReply> ReleaseAsync(ulong id, ulong handle) =>
        SendAsync(FuseOpcode.Release, id, Bytes(new FuseLayout.ReleaseIn { Fh = handle }));

    /// <summary>Takes the events published so far.</summary>
    public List<ProxyEvent> Published()
    {
        List<ProxyEvent> published = [];
        while (_events.Reader.TryRead(out var next))
            published.Add(next);
        return published;
    }

    /// <summary>Takes the refusals published so far, leaving out the snapshots' events.</summary>
    public List<GitChangeRefused> Refusals() => [.. Published().OfType<GitChangeRefused>()];

    /// <summary>Takes the one refusal published so far.</summary>
    public GitChangeRefused Refusal() => Assert.Single(Refusals());

    public async ValueTask DisposeAsync()
    {
        Channel.Unmount();
        await _stop.CancelAsync();
        try
        {
            await Running.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (IOException)
        {
            // A test that broke the connection checks the failure itself.
        }
        _events.Dispose();
        Export.Dispose();
        _stop.Dispose();
    }
}

/// <summary>A FUSE reply: its error (0 or a negative errno) and its body.</summary>
internal sealed record FuseReply(int Error, byte[] Body)
{
    /// <summary>Reads the body's fixed part.</summary>
    public T Read<T>()
        where T : struct
    {
        Assert.Equal(0, Error);
        Assert.True(Body.Length >= Unsafe.SizeOf<T>(), $"a reply of {Body.Length} bytes");
        return MemoryMarshal.Read<T>(Body);
    }
}
