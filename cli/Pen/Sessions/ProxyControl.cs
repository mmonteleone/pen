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
/// <para>Every exchange has a deadline, past which the bridge is killed and the call fails. When the bridge fails
/// before a reply (it ends, or sends a line that isn't a reply, as Docker's exec errors are), the proxy may have gone
/// away (killed, restarting, not yet listening, or stopping with the session), so Pen reads the container's state:
/// one that has stopped for good ends the call, and otherwise Pen waits, within a bound, for it to run and reopens.
/// After a reopen it first re-sends the policy this client last put in force, since a restarted pen-proxy starts
/// from proxy.json. A proxy whose agent's container has stopped won't run again: it ran in that container's PID
/// namespace, which went with it, so the session is ending.</para>
/// </remarks>
/// <param name="compose">The session's compose calls.</param>
/// <param name="user">The user the session's proxy runs as, uid:gid, which the bridge runs as too.</param>
/// <param name="name">The session's name, for messages.</param>
/// <param name="agent">The session's agent container, whose PID namespace the proxy runs in.</param>
/// <param name="proxyStartedMarker">The session's <see cref="SessionDir.ProxyStartedMarker"/>: once it's there, a
/// missing proxy container was removed, not one still to be created.</param>
/// <param name="timing">The deadlines and waits.</param>
/// <param name="clock">The clock the wait for a restart is timed by.</param>
/// <param name="service">The proxy's compose service: proxy, or in a docker session proxy-dind, whose container runs in
/// dind's PID namespace (then <paramref name="agent"/> is dind's container, and <paramref name="proxyStartedMarker"/>
/// <see cref="SessionDir.ProxyDindStartedMarker"/>).</param>
internal sealed class ProxyControl(
    ComposeClient compose,
    string user,
    string name,
    string agent,
    string proxyStartedMarker,
    ProxyControlTiming timing,
    TimeProvider clock,
    string service = ProxyControl.ProxyService)
    : IDisposable
{
    /// <summary>The session's proxy's compose service.</summary>
    public const string ProxyService = "proxy";

    /// <summary>The compose service of a docker session's proxy-dind.</summary>
    public const string DindService = "proxy-dind";

    /// <summary>The most a container state check may print: one short word, with room to spare.</summary>
    private const int StateOutputLimit = 4096;

    /// <summary>The most of a line that isn't a reply quoted in the error.</summary>
    private const int QuotedLength = 200;

    private ProcLink? _bridge;

    /// <summary>The last policy this client put in force, re-sent after a reopen.</summary>
    private ControlRequest.SetPolicy? _inForce;

    /// <summary>Talks to <paramref name="session"/>'s proxy as the user it runs as.</summary>
    /// <param name="session">The session.</param>
    /// <param name="env">The env the session started with, from its session.env.</param>
    /// <param name="clock">The clock.</param>
    /// <exception cref="PenException">The env has no valid PEN_UID or PEN_GID.</exception>
    /// <param name="timing">The deadlines and waits; <see cref="ProxyControlTiming.Default"/> unless given.</param>
    public static ProxyControl ForSession(
        SessionDir session,
        IReadOnlyDictionary<string, string> env,
        TimeProvider clock,
        ProxyControlTiming? timing = null) =>
        new(new ComposeClient(session, env), ReadUser(env), session.ComposeProject, session.Container,
            session.ProxyStartedMarker, timing ?? ProxyControlTiming.Default, clock);

    /// <summary>Talks to a docker session's proxy-dind as the user it runs as.</summary>
    /// <param name="session">The session.</param>
    /// <param name="env">The env the session started with, from its session.env.</param>
    /// <param name="clock">The clock.</param>
    /// <param name="timing">The deadlines and waits; <see cref="ProxyControlTiming.Default"/> unless given.</param>
    /// <exception cref="PenException">The env has no valid PEN_UID or PEN_GID.</exception>
    public static ProxyControl ForDind(
        SessionDir session,
        IReadOnlyDictionary<string, string> env,
        TimeProvider clock,
        ProxyControlTiming? timing = null) =>
        new(new ComposeClient(session, env), ReadUser(env), session.ComposeProject, session.DindContainer,
            session.ProxyDindStartedMarker, timing ?? ProxyControlTiming.Default, clock, DindService);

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

    /// <summary>The command the bridge runs in the proxy's container as <paramref name="user"/>.</summary>
    /// <remarks>Root there (the host user, under rootless Docker) gets the container's added capabilities on exec, so
    /// it runs <c>pen-proxy control</c> through setpriv with the drop the proxy's start script makes before it runs
    /// pen-proxy. It needs none: pen-proxy runs as root too then, so the control socket is root's own. Any other user
    /// gets no effective capabilities on exec, and couldn't change its bounding set or securebits.</remarks>
    /// <param name="user">The user, uid:gid, both decimal IDs.</param>
    internal static string[] BridgeCommand(string user)
    {
        if (!user.StartsWith("0:", StringComparison.Ordinal))
            return ["pen-proxy", "control"];
        return
        [
            // Mirrors proxy/start.sh's drop: no supplementary groups, no capabilities in any set, root given none on
            // exec, and no way to gain privileges again.
            "/bin/setpriv", "--reuid=0", $"--regid={user[2..]}", "--clear-groups",
            "--inh-caps=-all", "--ambient-caps=-all", "--bounding-set=-all",
            "--securebits=+noroot,+noroot_locked,+no_setuid_fixup,+no_setuid_fixup_locked,+keep_caps_locked",
            "--no-new-privs", "--", "/usr/local/bin/pen-proxy", "control",
        ];
    }

    /// <summary>Puts <paramref name="policy"/> in force as <paramref name="revision"/>, unless a newer revision is in
    /// force already.</summary>
    /// <returns>The revision in force: <paramref name="revision"/>, or a newer one the proxy already held.</returns>
    /// <exception cref="PenException">The proxy refused it (a different policy holds that revision, say), didn't
    /// answer in time, or couldn't be reached, its container not running.</exception>
    public long SetPolicy(EgressPolicy policy, long revision) =>
        SetPolicyIfRunning(policy, revision) ?? throw NotRunning();

    /// <summary>Puts <paramref name="policy"/> in force as <paramref name="revision"/>, as <see cref="SetPolicy"/>
    /// does, unless there's no proxy for it to reach.</summary>
    /// <returns>The revision in force; or null when no proxy has been started yet (the session is starting), so the
    /// one that starts reads its policy from proxy.json, or when the agent's container has stopped, so the session is
    /// ending and nothing is left to enforce a policy.</returns>
    /// <exception cref="PenException">The proxy refused it, didn't answer in time, or couldn't be reached otherwise,
    /// or its container has stopped or was removed while the agent runs, leaving the session without a network.
    /// </exception>
    public long? SetPolicyIfRunning(EgressPolicy policy, long revision)
    {
        var request = new ControlRequest.SetPolicy(revision, PolicyData.From(policy));
        long inForce;
        try
        {
            inForce = Converse(bridge => Apply(bridge, request), resend: false);
        }
        catch (ProxyAbsentException absent) when (absent.Absence != ProxyAbsence.Stopped)
        {
            return null;
        }
        catch (ProxyAbsentException)
        {
            throw Stopped();
        }
        catch (PenException) when (HasAgentStopped())
        {
            // The session ended under the call, which may then fail otherwise: its teardown removes compose.yaml,
            // which the bridge and the state checks need.
            return null;
        }
        if (inForce == revision)
            _inForce = request;
        return inForce;
    }

    /// <summary>Reads the proxy's readiness and counters.</summary>
    /// <exception cref="PenException">The proxy didn't answer in time, or couldn't be reached.</exception>
    public ControlReply.Status ReadStatus()
    {
        try
        {
            return Converse(bridge => Ask<ControlReply.Status>(bridge, new ControlRequest.Status()), resend: true);
        }
        catch (ProxyAbsentException absent)
        {
            throw Describe(absent);
        }
    }

    /// <summary>Gets the longest <see cref="ReadStatusOnce"/> waits for the proxy before it either ends or tells its
    /// caller the status is overdue: for its hello over a new bridge, then for the status.</summary>
    public TimeSpan StatusOnceWithin => timing.Exchange + timing.Answer;

    /// <summary>Gets the longest <see cref="ReadStatusOnce"/> goes on reading once it has told its caller the status
    /// is overdue: what's left of <see cref="ProxyControlTiming.Exchange"/> past
    /// <see cref="ProxyControlTiming.Answer"/>.</summary>
    public TimeSpan OverdueStatusWithin =>
        timing.Exchange > timing.Answer ? timing.Exchange - timing.Answer : TimeSpan.Zero;

    /// <summary>Reads the proxy's readiness once, over the open bridge or a new one, without waiting for a proxy
    /// that went away to come back.</summary>
    /// <param name="overdue">Called once the status hasn't come within <see cref="ProxyControlTiming.Answer"/>, when
    /// <see cref="ProxyControlTiming.Exchange"/> is longer: the read then goes on over the same bridge until the
    /// exchange's deadline, counted from the request, however long this takes.</param>
    /// <exception cref="PenException">The proxy didn't answer within the deadlines (a new bridge's hello within
    /// <see cref="ProxyControlTiming.Exchange"/>, the status within the longer of
    /// <see cref="ProxyControlTiming.Answer"/> and the exchange), or couldn't be reached: the message says how.
    /// </exception>
    public ControlReply.Status ReadStatusOnce(Action? overdue = null)
    {
        try
        {
            _bridge ??= Open();
            var asked = clock.GetTimestamp();
            Send(_bridge, new ControlRequest.Status());
            var read = _bridge.Read(timing.Answer);
            var within = timing.Answer;
            if (read is LinkRead.TimedOut && OverdueStatusWithin > TimeSpan.Zero)
            {
                overdue?.Invoke();
                within = timing.Exchange;
                var left = within - clock.GetElapsedTime(asked);
                // A reply that came while the caller was busy is still taken.
                read = _bridge.Read(left > TimeSpan.Zero ? left : TimeSpan.Zero);
            }
            var reply = Receive(_bridge, read, within);
            return reply as ControlReply.Status ?? throw Unexpected(reply);
        }
        catch (ProxyGoneException gone)
        {
            DropBridge();
            throw new PenException($"couldn't reach the proxy of the session {name}: {gone.Message}");
        }
        catch
        {
            DropBridge();
            throw;
        }
    }

    /// <summary>Subscribes to the proxy's events, on a connection of their own, which takes requests too (asks and
    /// answers) with this client's deadline for each reply.</summary>
    /// <returns>The stream; the caller disposes it.</returns>
    /// <exception cref="PenException">The proxy didn't answer in time, or couldn't be reached.</exception>
    public ProxyEventStream Subscribe()
    {
        try
        {
            return Retrying(() =>
            {
                var bridge = Open();
                try
                {
                    Ask<ControlReply.Subscribed>(bridge, new ControlRequest.Subscribe());
                    return new ProxyEventStream(bridge, timing.Exchange, timing.Grace, clock);
                }
                catch
                {
                    bridge.Dispose();
                    throw;
                }
            });
        }
        catch (ProxyAbsentException absent)
        {
            throw Describe(absent);
        }
    }

    private PenException NotRunning() => new($"couldn't reach the proxy of the session {name}: it isn't running");

    /// <summary>Says the proxy stopped and stays stopped: pen-proxy exits 0 when stopped, which Docker doesn't
    /// restart (restart: on-failure), and a removed container doesn't come back.</summary>
    private PenException Stopped() => new(
        $"the proxy of the session {name} has stopped, so the session has no network",
        hint: "end the session and start it again");

    private PenException Describe(ProxyAbsentException absent) =>
        absent.Absence == ProxyAbsence.Stopped ? Stopped() : NotRunning();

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
        void SayWaiting()
        {
            if (said)
                return;
            Out.WriteLine($"waiting for the proxy of the session {name} to restart");
            said = true;
        }

        var gones = 0;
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
                // Said once there's something to wait for: not for a session that's starting or ending.
                if (++gones > 1)
                    SayWaiting();
                Retry.Wait(timing.Poll);
                AwaitRunning(started, gone, SayWaiting);
            }
        }
    }

    /// <summary>Waits until the session's proxy container runs, within what's left of the bound.</summary>
    /// <param name="started">When the call began, which the bound counts from.</param>
    /// <param name="gone">How the proxy went away, for the error.</param>
    /// <param name="waiting">Called whenever a check finds the proxy on its way back.</param>
    /// <exception cref="ProxyAbsentException">There's no such container, it has stopped for good, or so has the
    /// agent's.</exception>
    /// <exception cref="PenException">It didn't run in time.</exception>
    private void AwaitRunning(long started, ProxyGoneException gone, Action waiting)
    {
        var left = timing.Restart - clock.GetElapsedTime(started);
        var settled = Retry.Poll(
                () =>
                {
                    var state = ReadSettledState();
                    if (state is null)
                        waiting();
                    return state;
                },
                timing.Poll, left > TimeSpan.Zero ? left : TimeSpan.Zero, clock)
            ?? throw new PenException($"couldn't reach the proxy of the session {name}: {gone.Message}");
        if (settled.Absence is { } absence)
            throw new ProxyAbsentException(absence);
    }

    /// <summary>Reads the state of the session's proxy, once it's one that waiting won't change.</summary>
    /// <returns>The state; or null while it's on its way (restarting, say) or Docker couldn't say.</returns>
    private SettledState? ReadSettledState()
    {
        var state = ReadState();
        if (state == "running")
            return SettledState.Running;
        // No container before Pen has started one is one still to be created; after, one that was removed.
        if (state == "" && !File.Exists(proxyStartedMarker))
            return new(ProxyAbsence.NotCreated);
        // Once the agent's container has stopped, the proxy can't come back: Docker tries to restart it, as its
        // processes were killed, and fails, as the PID namespace it ran in has gone. Teardown may have removed
        // compose.yaml, or the proxy, too, so its state can't be read.
        if (HasAgentStopped())
            return new(ProxyAbsence.AgentStopped);
        return state is "" or "exited" or "dead" ? new(ProxyAbsence.Stopped) : null;
    }

    /// <summary>Reads the state of the session's proxy container: running, restarting, exited and so on.</summary>
    /// <returns>The state; empty when there's no such container; or null when Docker couldn't say.</returns>
    /// <remarks>A container Docker is about to restart is restarting, not exited, so exited is for good.</remarks>
    private string? ReadState()
    {
        var result = Proc.CaptureBytes(
            compose.CreateStartInfo(["ps", "--all", "--format", "{{.State}}", service]),
            limit: StateOutputLimit, timeout: timing.Exchange);
        return result is { End: CaptureEnd.Exited, ExitCode: 0 } ? Encoding.UTF8.GetString(result.Stdout).Trim() : null;
    }

    /// <summary>Tells whether the session's agent container has stopped or is gone, so the session is ending.</summary>
    /// <returns>False while it's created, running or paused, or when Docker couldn't say.</returns>
    /// <remarks>Asks Docker by the container's name, which needs no compose.yaml.</remarks>
    private bool HasAgentStopped()
    {
        var result = Proc.CaptureBytes(
            Proc.CreateStartInfo("docker", ["ps", "--all", "--filter", $"name=^/?{agent}$", "--format", "{{.State}}"]),
            limit: StateOutputLimit, timeout: timing.Exchange);
        return result is { End: CaptureEnd.Exited, ExitCode: 0 }
            && Encoding.UTF8.GetString(result.Stdout).Trim() is "" or "exited" or "dead" or "removing";
    }

    /// <summary>Starts a bridge and says hello.</summary>
    /// <returns>The bridge, greeted.</returns>
    private ProcLink Open()
    {
        var bridge = Proc.StartLink(
            compose.CreateStartInfo(["exec", "-T", "-u", user, service, .. BridgeCommand(user)]),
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
        return Receive(bridge, timing.Exchange) switch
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
    /// <typeparamref name="TReply"/>, within <see cref="ProxyControlTiming.Exchange"/>.</summary>
    private TReply Ask<TReply>(ProcLink bridge, ControlRequest request) where TReply : ControlReply =>
        Ask<TReply>(bridge, request, timing.Exchange);

    /// <summary>Sends <paramref name="request"/> and reads its reply, which must be a
    /// <typeparamref name="TReply"/>, within <paramref name="within"/>.</summary>
    private TReply Ask<TReply>(ProcLink bridge, ControlRequest request, TimeSpan within) where TReply : ControlReply
    {
        Send(bridge, request);
        var reply = Receive(bridge, within);
        return reply as TReply ?? throw Unexpected(reply);
    }

    /// <summary>Writes <paramref name="request"/> to <paramref name="bridge"/> as one line.</summary>
    /// <exception cref="PenException">It's over <see cref="ControlProtocol.MaxLineBytes"/>.</exception>
    internal static void Send(ProcLink bridge, ControlRequest request)
    {
        var line = JsonSerializer.SerializeToUtf8Bytes(request, ControlJson.Default.ControlRequest);
        if (line.Length > ControlProtocol.MaxLineBytes)
            throw new PenException($"the request is over {ControlProtocol.MaxLineBytes} bytes, too long to send");
        bridge.Send(line);
    }

    /// <summary>Reads the next reply within <paramref name="within"/>.</summary>
    /// <exception cref="ProxyGoneException">The bridge ended, or sent a line that isn't a reply, so the proxy may have
    /// gone away.</exception>
    /// <exception cref="PenException">It didn't come in time (the bridge is killed), or was over the limit.
    /// </exception>
    private ControlReply Receive(ProcLink bridge, TimeSpan within) => Receive(bridge, bridge.Read(within), within);

    /// <summary>Takes <paramref name="read"/>, a read of <paramref name="bridge"/>, as the next reply, read within
    /// <paramref name="within"/>.</summary>
    /// <exception cref="ProxyGoneException">The bridge ended, or sent a line that isn't a reply, so the proxy may have
    /// gone away.</exception>
    /// <exception cref="PenException">It didn't come in time (the bridge is killed), or was over the limit.
    /// </exception>
    private ControlReply Receive(ProcLink bridge, LinkRead read, TimeSpan within)
    {
        switch (read)
        {
            case LinkRead.Line line:
                // Docker writes some exec errors to the bridge's stdout ("cannot exec in a stopped state"), so the
                // line says nothing for sure: the container's state decides, and a running proxy that keeps
                // sending one fails the call once the bound is up.
                return ParseReply(line.Bytes) ?? throw new ProxyGoneException(
                    $"it sent something that isn't a control reply: {Out.Field(Quote(line.Bytes))}");
            case LinkRead.TimedOut:
                bridge.Kill();
                throw new PenException(
                    $"the proxy of the session {name} didn't answer within {within.TotalSeconds:0.##} s");
            case LinkRead.OverLimit:
                throw new PenException(
                    $"the proxy of the session {name} sent a line over {ControlProtocol.MaxLineBytes} bytes");
            case LinkRead.Ended ended:
                throw new ProxyGoneException(DescribeEnd(ended));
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

    /// <summary>Quotes the start of a line that isn't a reply, for the error.</summary>
    /// <returns>Its first <see cref="QuotedLength"/> characters, with an ellipsis if there's more.</returns>
    private static string Quote(byte[] line)
    {
        var text = Encoding.UTF8.GetString(line);
        return text.Length <= QuotedLength ? text : string.Concat(text.AsSpan(0, QuotedLength), "…");
    }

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

    /// <summary>The bridge failed before a reply, so the proxy may have gone away; it may come back.</summary>
    /// <remarks>Only the container's state, read after, tells whether the call can count the proxy as absent; a
    /// proxy that runs is never taken as having applied anything it didn't answer.</remarks>
    /// <param name="message">What happened.</param>
    private sealed class ProxyGoneException(string message) : Exception(message);

    /// <summary>Why the proxy isn't running and won't be without Pen starting it.</summary>
    private enum ProxyAbsence
    {
        /// <summary>There's no proxy container, and Pen hasn't started one yet.</summary>
        NotCreated,

        /// <summary>The proxy's container has stopped for good, or was removed, while the agent's runs.</summary>
        Stopped,

        /// <summary>The agent's container has stopped, so the session is ending and its proxy can't come back.
        /// </summary>
        AgentStopped,
    }

    /// <summary>A state of the proxy that waiting won't change.</summary>
    /// <param name="Absence">Why it isn't running, or null when it is.</param>
    private sealed record SettledState(ProxyAbsence? Absence)
    {
        public static SettledState Running { get; } = new(Absence: null);
    }

    /// <summary>The proxy's container isn't running and isn't on its way.</summary>
    /// <param name="absence">Why.</param>
    private sealed class ProxyAbsentException(ProxyAbsence absence) : Exception
    {
        public ProxyAbsence Absence { get; } = absence;
    }
}

/// <summary>The control client's deadlines and waits.</summary>
/// <param name="Exchange">How long each reply, or a check of the proxy container's state, may take before the bridge
/// or the check is killed.</param>
/// <param name="Answer">How long <see cref="ProxyControl.ReadStatusOnce"/> waits for the status, once the bridge is
/// open, before it tells its caller the status is overdue and reads on until <paramref name="Exchange"/> is up, or,
/// where that's no longer, kills the bridge.</param>
/// <param name="Restart">How long a call waits, in all, for a proxy that went away to come back.</param>
/// <param name="Poll">How long to wait between checks that it's back.</param>
/// <param name="Grace">How long a closed bridge has to exit before it's killed.</param>
internal sealed record ProxyControlTiming(
    TimeSpan Exchange, TimeSpan Answer, TimeSpan Restart, TimeSpan Poll, TimeSpan Grace)
{
    /// <summary>Gets the timing sessions use.</summary>
    public static ProxyControlTiming Default { get; } = new(
        Exchange: TimeSpan.FromSeconds(10), Answer: TimeSpan.FromSeconds(10), Restart: TimeSpan.FromSeconds(30),
        Poll: TimeSpan.FromMilliseconds(250), Grace: TimeSpan.FromSeconds(2));

    /// <summary>Gets the timing of a session's own check that its proxy is ready (<see cref="ProxyLiveness"/>), which
    /// pauses the agent when a status over the bridge it keeps open doesn't come back within 1 s, and takes the
    /// proxy as unanswering when it doesn't come back within 2 s.</summary>
    /// <remarks>A new bridge's hello, which takes starting docker compose exec, has 2 s: the check opens one only at
    /// its first look, after a look that paused the agent, or while the proxy first starts.</remarks>
    public static ProxyControlTiming Liveness { get; } = new(
        Exchange: TimeSpan.FromSeconds(2), Answer: TimeSpan.FromSeconds(1), Restart: TimeSpan.Zero,
        Poll: TimeSpan.FromMilliseconds(250), Grace: TimeSpan.FromSeconds(1));
}
