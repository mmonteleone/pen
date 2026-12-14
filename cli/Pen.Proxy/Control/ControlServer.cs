using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Pen.Proxy.Configuration;
using Pen.Proxy.Diagnostics;
using Pen.Proxy.Health;
using Pen.Proxy.Hosting;
using Pen.Proxy.Platform;
using Pen.Shared.Control;

namespace Pen.Proxy.Control;

/// <summary>Listens on the control socket and serves each connection on its own.</summary>
/// <remarks>
/// The socket is mode 0600 in a directory of mode 0700, both the server's user's own, so only that user (and root)
/// can connect: pen does, through <c>pen-proxy control</c> run with <c>docker exec</c> as the host user. The agent
/// shares the container's PID namespace and may share that user, so what keeps it from reaching the socket through
/// <c>/proc/&lt;pid&gt;/root</c> of the server or a bridge is that each is non-dumpable from its execve on: the image
/// makes its programs mode 0111 and the container holds neither CAP_DAC_OVERRIDE nor CAP_DAC_READ_SEARCH (start.sh
/// checks), so Linux marks a process that can't read its program non-dumpable (given fs.suid_dumpable of 0 or 2,
/// which start.sh also checks). That holds only while nothing in the shared PID namespace has CAP_SYS_PTRACE in this
/// user namespace: a process with it gets everything, whatever the dumpability. A descriptor opened in the moment
/// before would stay usable, so the server's own <c>prctl</c> is only a backstop, which <c>status</c> reports.
/// </remarks>
internal sealed partial class ControlServer(
    IOptions<ProxyOptions> options,
    ControlHandler handler,
    ProxyMetrics metrics,
    Readiness readiness,
    TimeProvider time,
    ILogger<ControlServer> logger) : ProxyService(ControlChannel.ComponentName, readiness)
{
    private const int Backlog = 16;
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode SocketMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly ControlOptions _settings = options.Value.Control;

    protected override async Task ServeAsync(CancellationToken stoppingToken)
    {
        using var listener = Listen(_settings.SocketPath);
        LogListening(logger, _settings.SocketPath);
        Readiness.Report(Component, HealthState.Ready, null);
        // Touched only by this loop. Connection tasks never fail.
        List<Task> connections = [];
        try
        {
            while (true)
            {
                var socket = await listener.AcceptAsync(stoppingToken);
                metrics.ControlConnections.Add(1);
                connections.RemoveAll(static connection => connection.IsCompleted);
                if (connections.Count >= _settings.MaxConnections)
                {
                    await RefuseAsync(socket, stoppingToken);
                    continue;
                }
                connections.Add(ControlConnection.RunAsync(socket, handler, time, logger, stoppingToken));
            }
        }
        finally
        {
            listener.Dispose();
            TryDeleteSocket(_settings.SocketPath);
            // Each ends once the stop cancels it.
            await Task.WhenAll(connections);
        }
    }

    /// <summary>Makes the control socket, owner-only from its first moment, and listens on it.</summary>
    /// <exception cref="InvalidOperationException">Its directory isn't the server's user's own.</exception>
    private static Socket Listen(string socketPath)
    {
        PrepareDirectory(Path.GetDirectoryName(socketPath) ?? socketPath);
        // Left by an earlier run: only this user could have made anything in its directory.
        File.Delete(socketPath);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            // Linux creates the socket's file with the descriptor's mode less the umask, so it's never more open.
            if (OperatingSystem.IsLinux())
                Native.SetMode(socket.SafeHandle, SocketMode);
            socket.Bind(new UnixDomainSocketEndPoint(socketPath));
            File.SetUnixFileMode(socketPath, SocketMode);
            socket.Listen(Backlog);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>Makes <paramref name="directory"/> if it's missing, and makes sure it's a directory only the server's
    /// user can enter.</summary>
    /// <exception cref="InvalidOperationException">It's a symlink, or another user's.</exception>
    private static void PrepareDirectory(string directory)
    {
        var info = new DirectoryInfo(directory);
        if (!info.Exists && info.LinkTarget is null)
        {
            Directory.CreateDirectory(directory, OwnerOnly);
            info.Refresh();
        }
        if (info.LinkTarget is not null)
            throw new InvalidOperationException($"the control socket's directory {directory} is a symlink");
        try
        {
            // Only the owner can change the mode, and the server holds no capabilities.
            File.SetUnixFileMode(directory, OwnerOnly);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException(
                $"the control socket's directory {directory} belongs to another user", ex);
        }
    }

    /// <summary>Tells a connection over the limit so, and closes it.</summary>
    private async Task RefuseAsync(Socket socket, CancellationToken stoppingToken)
    {
        using (socket)
        {
            LogBusy(logger, _settings.MaxConnections);
            var refusal = JsonSerializer.SerializeToUtf8Bytes<ControlReply>(
                new ControlReply.Error(
                    ControlErrors.Busy, $"pen-proxy serves {_settings.MaxConnections} control connections at once"),
                ControlJson.Default.ControlReply);
            try
            {
                // A few bytes into an empty socket buffer: this doesn't wait on the client.
                await socket.SendAsync((byte[])[.. refusal, (byte)'\n'], SocketFlags.None, stoppingToken);
            }
            catch (SocketException)
            {
                // It went away first.
            }
        }
    }

    private static void TryDeleteSocket(string socketPath)
    {
        try
        {
            File.Delete(socketPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next run deletes it before binding.
        }
    }

    [LoggerMessage(EventId = 30, Level = LogLevel.Information, Message = "control channel listening on {Path}")]
    private static partial void LogListening(ILogger logger, string path);

    [LoggerMessage(EventId = 35, Level = LogLevel.Warning,
        Message = "refused a control connection: {Limit} are open already")]
    private static partial void LogBusy(ILogger logger, int limit);
}
