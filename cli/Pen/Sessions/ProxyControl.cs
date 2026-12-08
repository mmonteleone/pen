using System.Globalization;
using System.Text;
using System.Text.Json;
using Pen.Platform;
using Pen.Shared.Control;
using Pen.Shared.Egress;

namespace Pen.Sessions;

/// <summary>Talks to a running session's pen-proxy over its control channel.</summary>
/// <remarks>
/// <para>Each conversation runs <c>pen-proxy control</c> in the session's proxy container with <c>docker compose
/// exec</c>, as the server's user (the control socket is that user's alone), and speaks
/// <see cref="ControlProtocol"/> over its stdin and stdout. The project, container, user and command come from the
/// session dir and Pen itself, never from anything the agent can write.</para>
/// <para>Every exchange has a deadline, past which the bridge is killed and the call fails. When the bridge ends
/// because the proxy went away (killed, restarting, not yet listening), Pen waits, within a bound, for the container
/// to run again and reopens; after a reopen it first re-sends the policy this client last put in force, since a
/// restarted pen-proxy starts from proxy.json.</para>
/// </remarks>
/// <param name="compose">The session's compose calls.</param>
/// <param name="user">The user the session's proxy runs as, uid:gid, which the bridge runs as too.</param>
/// <param name="name">The session's name, for messages.</param>
/// <param name="timing">The deadlines and waits.</param>
/// <param name="clock">The clock the wait for a restart is timed by.</param>
internal sealed class ProxyControl(
    ComposeClient compose, string user, string name, ProxyControlTiming timing, TimeProvider clock) : IDisposable
{
    /// <summary>The most a container state check may print: one short word, with room to spare.</summary>
    private const int StateOutputLimit = 4096;

    private ProcLink? _bridge;

    /// <summary>The last policy this client put in force, re-sent after a reopen.</summary>
    private ControlRequest.SetPolicy? _inForce;

    /// <summary>Talks to <paramref name="session"/>'s proxy as the user it runs as.</summary>
    /// <param name="session">The session.</param>
    /// <param name="env">The env the session started with, from its session.env.</param>
    /// <param name="clock">The clock.</param>
    /// <exception cref="PenException">The env has no valid PEN_UID or PEN_GID.</exception>
    public static ProxyControl ForSession(
        SessionDir session, IReadOnlyDictionary<string, string> env, TimeProvider clock) =>
        new(new ComposeClient(session, env), ReadUser(env), session.ComposeProject, ProxyControlTiming.Default,
            clock);

    /// <summary>Reads the user the session's containers run as, uid:gid, from its env.</summary>
    /// <remarks>PEN_UID and PEN_GID, which Pen wrote to session.env in its runtime dir, where the agent can't write:
    /// the host user's IDs, or 0 under rootless Docker, where root in a container is the host user.</remarks>
    /// <exception cref="PenException">Either is missing or isn't a decimal ID.</exception>
    internal static string ReadUser(IReadOnlyDictionary<string, string> env) =>
        $"{ReadId(env, "PEN_UID")}:{ReadId(env, "PEN_GID")}";

    private static uint ReadId(IReadOnlyDictionary<string, string> env, string name) =>
        env.TryGetValue(name, out var value)
            && uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && id != uint.MaxValue
            ? id
            : throw new PenException($"the session's env has no valid {name}");

    /// <summary>Puts <paramref name="policy"/> in force as <paramref name="revision"/>, unless a newer revision is in
    /// force already.</summary>
    /// <returns>The revision in force: <paramref name="revision"/>, or a newer one the proxy already held.</returns>
    /// <exception cref="PenException">The proxy refused it (a different policy holds that revision, say), didn't
    /// answer in time, or couldn't be reached.</exception>
    public long SetPolicy(EgressPolicy policy, long revision)
    {
        var request = new ControlRequest.SetPolicy(revision, PolicyData.From(policy));
        var inForce = Converse(bridge => Apply(bridge, request), resend: false);
        if (inForce == revision)
            _inForce = request;
        return inForce;
    }

    /// <summary>Reads the proxy's readiness and counters.</summary>
    /// <exception cref="PenException">The proxy didn't answer in time, or couldn't be reached.</exception>
    public ControlReply.Status ReadStatus() =>
        Converse(bridge => Ask<ControlReply.Status>(bridge, new ControlRequest.Status()), resend: true);

    /// <summary>Subscribes to the proxy's events, on a connection of their own.</summary>
    /// <returns>The stream; the caller disposes it.</returns>
    /// <exception cref="PenException">The proxy didn't answer in time, or couldn't be reached.</exception>
    public ProxyEventStream Subscribe() => Retrying(() =>
    {
        var bridge = Open();
        try
        {
            Ask<ControlReply.Subscribed>(bridge, new ControlRequest.Subscribe());
            return new ProxyEventStream(bridge, timing.Grace);
        }
        catch
        {
            bridge.Dispose();
            throw;
        }
    });

    /// <summary>Closes the conversation, letting the bridge finish first.</summary>
    public void Dispose() => DropBridge();

    /// <summary>Runs <paramref name="exchange"/> on the open bridge, opening one first if needed.</summary>
    /// <param name="exchange">The requests and replies.</param>
    /// <param name="resend">Whether a newly opened bridge first re-sends the policy in force.</param>
    private T Converse<T>(Func<ProcLink, T> exchange, bool resend) => Retrying(() =>
    {
        try
        {
            if (_bridge is null)
            {
                _bridge = Open();
                if (resend && _inForce is { } inForce)
                    Apply(_bridge, inForce);
            }
            return exchange(_bridge);
        }
        catch
        {
            // A failed exchange leaves the conversation in an unknown state.
            DropBridge();
            throw;
        }
    });

    /// <summary>Runs <paramref name="attempt"/>, and again while the proxy is gone and has time to come back.</summary>
    /// <exception cref="PenException">It failed otherwise, or the proxy didn't come back in time.</exception>
    private T Retrying<T>(Func<T> attempt)
    {
        var started = clock.GetTimestamp();
        var said = false;
        while (true)
        {
            try
            {
                return attempt();
            }
            catch (ProxyGoneException gone)
            {
                if (clock.GetElapsedTime(started) >= timing.Restart)
                    throw new PenException($"couldn't reach the proxy of the session {name}: {gone.Message}");
                if (!said)
                {
                    Out.WriteLine($"waiting for the proxy of the session {name} to restart");
                    said = true;
                }
                Retry.Wait(timing.Poll);
                AwaitRunning(started, gone);
            }
        }
    }

    /// <summary>Waits until the session's proxy container runs, within what's left of the bound.</summary>
    /// <exception cref="PenException">It didn't run in time, or it's gone or has stopped for good.</exception>
    private void AwaitRunning(long started, ProxyGoneException gone)
    {
        var left = timing.Restart - clock.GetElapsedTime(started);
        var state = Retry.Poll(ReadSettledState, timing.Poll, left > TimeSpan.Zero ? left : TimeSpan.Zero, clock);
        switch (state)
        {
            case "running":
                return;
            case "" or "exited" or "dead":
                throw new PenException($"couldn't reach the proxy of the session {name}: it isn't running");
            default:
                throw new PenException($"couldn't reach the proxy of the session {name}: {gone.Message}");
        }
    }

    /// <summary>Reads the state of the session's proxy container, once it's one that waiting won't change.</summary>
    /// <returns>running, exited, dead or empty (no such container); or null while it's on its way (restarting,
    /// say) or Docker couldn't say.</returns>
    private string? ReadSettledState() =>
        ReadState() is { } state && state is "running" or "" or "exited" or "dead" ? state : null;

    /// <summary>Reads the state of the session's proxy container: running, restarting, exited and so on.</summary>
    /// <returns>The state; empty when there's no such container; or null when Docker couldn't say.</returns>
    /// <remarks>A container Docker is about to restart is restarting, not exited, so exited is for good.</remarks>
    private string? ReadState()
    {
        var result = Proc.CaptureBytes(
            compose.CreateStartInfo(["ps", "--all", "--format", "{{.State}}", "proxy"]),
            limit: StateOutputLimit, timeout: timing.Exchange);
        return result is { End: CaptureEnd.Exited, ExitCode: 0 } ? Encoding.UTF8.GetString(result.Stdout).Trim() : null;
    }

    /// <summary>Starts a bridge and says hello.</summary>
    /// <returns>The bridge, greeted.</returns>
    private ProcLink Open()
    {
        var bridge = Proc.StartLink(
            compose.CreateStartInfo(["exec", "-T", "-u", user, "proxy", "pen-proxy", "control"]),
            ControlProtocol.MaxLineBytes);
        try
        {
            var hello = Ask<ControlReply.Hello>(bridge, new ControlRequest.Hello(ControlProtocol.Version));
            if (hello.Version != ControlProtocol.Version)
            {
                throw new PenException(
                    $"the proxy of the session {name} speaks control protocol {hello.Version}, and this pen " +
                    $"{ControlProtocol.Version}",
                    hint: "end the session and start it again with this pen");
            }
            return bridge;
        }
        catch
        {
            bridge.Dispose();
            throw;
        }
    }

    /// <summary>Sends <paramref name="request"/> and checks its revision comes back.</summary>
    /// <returns>The revision in force: the request's, or a newer one the proxy already held.</returns>
    private long Apply(ProcLink bridge, ControlRequest.SetPolicy request)
    {
        Send(bridge, request);
        return Receive(bridge) switch
        {
            ControlReply.Applied applied when applied.Revision == request.Revision => applied.Revision,
            ControlReply.Applied applied => throw new PenException(
                $"the proxy of the session {name} applied revision {applied.Revision} of the policy, " +
                $"not {request.Revision}"),
            ControlReply.Error { Code: ControlErrors.StaleRevision, Revision: { } held }
                when held > request.Revision => held,
            var other => throw Unexpected(other),
        };
    }

    /// <summary>Sends <paramref name="request"/> and reads its reply, which must be a
    /// <typeparamref name="TReply"/>.</summary>
    private TReply Ask<TReply>(ProcLink bridge, ControlRequest request) where TReply : ControlReply
    {
        Send(bridge, request);
        var reply = Receive(bridge);
        return reply as TReply ?? throw Unexpected(reply);
    }

    private static void Send(ProcLink bridge, ControlRequest request)
    {
        var line = JsonSerializer.SerializeToUtf8Bytes(request, ControlJson.Default.ControlRequest);
        if (line.Length > ControlProtocol.MaxLineBytes)
            throw new PenException($"the request is over {ControlProtocol.MaxLineBytes} bytes, too long to send");
        bridge.Send(line);
    }

    /// <summary>Reads the next reply within the exchange's deadline.</summary>
    /// <exception cref="ProxyGoneException">The bridge ended because the proxy went away.</exception>
    /// <exception cref="PenException">It didn't come in time (the bridge is killed), or the bridge failed otherwise.
    /// </exception>
    private ControlReply Receive(ProcLink bridge)
    {
        switch (bridge.Read(timing.Exchange))
        {
            case LinkRead.Line line:
                return ParseReply(line.Bytes) ?? throw new PenException(
                    $"the proxy of the session {name} sent something that isn't a control reply");
            case LinkRead.TimedOut:
                bridge.Kill();
                throw new PenException(
                    $"the proxy of the session {name} didn't answer within {timing.Exchange.TotalSeconds:0.#} s");
            case LinkRead.OverLimit:
                throw new PenException(
                    $"the proxy of the session {name} sent a line over {ControlProtocol.MaxLineBytes} bytes");
            case LinkRead.Ended ended when IsGone(ended):
                throw new ProxyGoneException(DescribeEnd(ended));
            case LinkRead.Ended ended:
                throw new PenException(
                    $"couldn't talk to the proxy of the session {name}: {DescribeEnd(ended)}");
            default:
                throw new PenException($"couldn't talk to the proxy of the session {name}");
        }
    }

    /// <summary>Parses one line from pen-proxy as a reply.</summary>
    /// <returns>The reply, or null when the line isn't one.</returns>
    internal static ControlReply? ParseReply(byte[] line)
    {
        try
        {
            return JsonSerializer.Deserialize(line, ControlJson.Default.ControlReply);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Tells whether the bridge ended because the proxy went away, and may be back.</summary>
    /// <remarks>137: Docker killed the container under the exec. 3: the bridge's connection failed. 0: the server
    /// closed the connection unasked, as it does when stopping. Docker says a container is restarting or not
    /// running, and the bridge that nothing listens yet.</remarks>
    private static bool IsGone(LinkRead.Ended ended) =>
        ended.ExitCode is 137 or 3 or 0
            || ended.StandardError.Contains("is restarting", StringComparison.Ordinal)
            || ended.StandardError.Contains("is not running", StringComparison.Ordinal)
            || ended.StandardError.Contains("isn't listening", StringComparison.Ordinal);

    private static string DescribeEnd(LinkRead.Ended ended)
    {
        if (ended.StandardError.Trim().Length > 0)
            return Out.Field(Docker.DescribeError(ended.StandardError));
        return ended.ExitCode switch
        {
            0 => "pen-proxy closed the connection",
            137 => "its container was stopped",
            _ => $"docker compose exec exited with status {ended.ExitCode}",
        };
    }

    /// <summary>Words a reply that isn't the one expected.</summary>
    private PenException Unexpected(ControlReply reply) => reply switch
    {
        ControlReply.Error error => new PenException(
            $"the proxy of the session {name} refused it: {Out.Field(error.Message)} ({Out.Field(error.Code)})"),
        _ => new PenException($"the proxy of the session {name} sent an unexpected reply"),
    };

    private void DropBridge()
    {
        var bridge = _bridge;
        _bridge = null;
        if (bridge is null)
            return;
        bridge.Close(timing.Grace);
        bridge.Dispose();
    }

    /// <summary>The bridge ended because the proxy went away; it may come back.</summary>
    /// <param name="message">What happened.</param>
    private sealed class ProxyGoneException(string message) : Exception(message);
}

/// <summary>The control client's deadlines and waits.</summary>
/// <param name="Exchange">How long each reply, or a check of the proxy container's state, may take before the bridge
/// or the check is killed.</param>
/// <param name="Restart">How long a call waits, in all, for a proxy that went away to come back.</param>
/// <param name="Poll">How long to wait between checks that it's back.</param>
/// <param name="Grace">How long a closed bridge has to exit before it's killed.</param>
internal sealed record ProxyControlTiming(TimeSpan Exchange, TimeSpan Restart, TimeSpan Poll, TimeSpan Grace)
{
    /// <summary>Gets the timing sessions use.</summary>
    public static ProxyControlTiming Default { get; } = new(
        TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(2));
}
