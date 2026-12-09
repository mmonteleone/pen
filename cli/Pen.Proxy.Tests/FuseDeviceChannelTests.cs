using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Pen.Proxy.GitFilter.Fuse;

namespace Pen.Proxy.Tests;

/// <summary>The channel over the FUSE device's descriptor, here a sequenced packet socket, which like /dev/fuse
/// reads one whole message a read (Linux only, as pen-proxy).</summary>
public sealed class FuseDeviceChannelTests : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private readonly FuseDeviceChannel? _channel;
    private readonly SafeFileHandle? _kernel;

    public FuseDeviceChannelTests()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var pair = new int[2];
        Assert.Equal(0, SocketPair(1, 5, 0, pair));
        _kernel = new SafeFileHandle(pair[1], ownsHandle: true);
        _channel = new FuseDeviceChannel(new SafeFileHandle(pair[0], ownsHandle: true));
    }

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private FuseDeviceChannel Channel => _channel!;

    public void Dispose()
    {
        _channel?.Dispose();
        _kernel?.Dispose();
    }

    [Fact]
    public async Task ReadsOneRequestARead()
    {
        SkipUnlessLinux();
        Send("first");
        Send("second request");

        Assert.Equal("first", await ReadAsync());
        Assert.Equal("second request", await ReadAsync());
    }

    [Fact]
    public async Task EachWaitingReadGetsARequestOfItsOwn()
    {
        SkipUnlessLinux();
        var buffers = Enumerable.Range(0, 4).Select(_ => new byte[64]).ToArray();
        var reads = buffers.Select(buffer => Channel.ReadAsync(buffer, Cancellation).AsTask()).ToArray();
        await Task.Delay(100, Cancellation);
        Assert.All(reads, read => Assert.False(read.IsCompleted));

        for (var i = 0; i < reads.Length; i++)
            Send($"request {i}");

        var lengths = await Task.WhenAll(reads).WaitAsync(Patience, Cancellation);
        var received = buffers.Select((buffer, i) => Encoding.UTF8.GetString(buffer, 0, lengths[i])).Order();
        Assert.Equal(["request 0", "request 1", "request 2", "request 3"], received);
    }

    [Fact]
    public async Task ACancelledWaitEndsAtOnce_AndLosesNoRequest()
    {
        SkipUnlessLinux();
        using var cancel = new CancellationTokenSource();
        var waiting = Channel.ReadAsync(new byte[64], cancel.Token).AsTask();
        await Task.Delay(50, Cancellation);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Patience, Cancellation));
        Send("after");

        Assert.Equal("after", await ReadAsync());
    }

    [Fact]
    public async Task ReadsZeroOnceTheConnectionIsGone()
    {
        SkipUnlessLinux();
        var waiting = Channel.ReadAsync(new byte[64], Cancellation).AsTask();
        await Task.Delay(50, Cancellation);

        _kernel!.Dispose();

        Assert.Equal(0, await waiting.WaitAsync(Patience, Cancellation));
        Assert.Equal(0, await Channel.ReadAsync(new byte[64], Cancellation));
    }

    [Fact]
    public async Task WritesEachReplyWhole()
    {
        SkipUnlessLinux();

        Assert.True(await Channel.WriteAsync("a reply"u8.ToArray()));

        var buffer = new byte[64];
        var read = Read(_kernel!, buffer, buffer.Length);
        Assert.Equal("a reply", Encoding.UTF8.GetString(buffer, 0, (int)read));
    }

    [Fact]
    public async Task DisposingFailsTheReadsStillWaiting()
    {
        SkipUnlessLinux();
        var waiting = Channel.ReadAsync(new byte[64], Cancellation).AsTask();
        await Task.Delay(50, Cancellation);

        Channel.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting.WaitAsync(Patience, Cancellation));
    }

    [Fact]
    public void OpenRefusesADescriptorThatIsntTheFuseDevice()
    {
        SkipUnlessLinux();
        using var file = File.OpenHandle("/dev/null", FileMode.Open, FileAccess.ReadWrite);
        var descriptor = Dup(file);

        var error = Assert.Throws<IOException>(() => FuseDeviceChannel.Open(descriptor));

        Assert.Contains("isn't open on /dev/fuse", error.Message, StringComparison.Ordinal);
    }

    private static void SkipUnlessLinux() =>
        Assert.SkipUnless(OperatingSystem.IsLinux(), "pen-proxy's FUSE device is Linux's");

    private void Send(string message)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        Assert.Equal(bytes.Length, (int)Write(_kernel!, bytes, bytes.Length));
    }

    private async Task<string> ReadAsync()
    {
        var buffer = new byte[64];
        var length = await Channel.ReadAsync(buffer, Cancellation).AsTask().WaitAsync(Patience, Cancellation);
        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    [DllImport("libc", EntryPoint = "socketpair", SetLastError = true)]
    private static extern int SocketPair(int domain, int type, int protocol, int[] descriptors);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint Read(SafeFileHandle fd, byte[] buffer, nint count);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern nint Write(SafeFileHandle fd, byte[] buffer, nint count);

    [DllImport("libc", EntryPoint = "dup", SetLastError = true)]
    private static extern int Dup(SafeFileHandle fd);
}
