using Pen.CommandLine;
using Pen.Configuration;
using Pen.Egress;
using Pen.Platform;
using Pen.Projects;
using Pen.Sessions;
using Pen.Shared.Control;
using Pen.Tools;

namespace Pen.Commands;

/// <summary>
/// Runs pen watch: shows each egress decision of the running sessions it watches as it's made, and, on a terminal,
/// asks about each request no rule allows, which the session's proxy holds while pen watch asks.
/// </summary>
/// <remarks>
/// <para>It reads no config until an answer needs it, so listing and letting a request through or refusing it work
/// with a broken config file. It looks for the sessions again every <see cref="ScanInterval"/>: it subscribes to each
/// new one once its proxy has started, drops the ones that ended, and subscribes again to one whose stream ended
/// while it runs (its proxy restarted), saying its asks ended.</para>
/// <para>It shows one ask at a time, oldest first, and an answer is always for the ask the user saw when they gave
/// it: the ask on screen changes only as the result of a key the user pressed (each a line of its own, read from
/// <see cref="KeyPresses"/>, so a one-letter answer needs no Enter). An ask that ends, however it ends, stays on
/// screen, saying how it ended, until the next key read, which applies to it (the answers that save a rule still save
/// it); a new ask waits behind it. A key read before an ask was shown, or within <see cref="AnswerGuard"/> after, is
/// dropped, never applied to it.</para>
/// <para>Everything stays on this thread, polling each stream and the input with short waits; the input has a reader
/// thread of its own (<see cref="InputLines"/>). Closing a stream ends this watcher's asks at the proxy.</para>
/// </remarks>
/// <param name="host">The host user's environment.</param>
/// <param name="startDir">The directory Pen was started in, whose sessions it watches without --all.</param>
/// <param name="answers">Stdin, which answers come from when it's a terminal.</param>
/// <param name="catalog">The recipes the config files' tools come from, for the answers that apply a policy.</param>
/// <param name="clock">The clock the looks, the asks' deadlines and the input's times run on.</param>
internal sealed class WatchCommand(
    HostEnv host,
    StartDir startDir,
    Answers answers,
    RecipeCatalog catalog,
    TimeProvider clock)
{
    /// <summary>How often the running sessions are looked for again.</summary>
    internal static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(2);

    /// <summary>How long after an ask is shown a line read is still dropped: one typed as it appeared was meant for
    /// what was on screen before, or for nothing.</summary>
    internal static readonly TimeSpan AnswerGuard = TimeSpan.FromSeconds(1);

    /// <summary>The least time between two notifications of asks shown: one shown sooner gets none, as it's on screen
    /// anyway.</summary>
    internal static readonly TimeSpan NotifyInterval = TimeSpan.FromSeconds(5);

    /// <summary>The title of the notification of an ask shown.</summary>
    private const string NotificationTitle = "pen watch";

    /// <summary>How long a look waits when nothing came.</summary>
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

    /// <summary>How long past its deadline an ask whose end never came (its event lost) counts as timed out.</summary>
    private static readonly TimeSpan EndGrace = TimeSpan.FromSeconds(5);

    /// <summary>The bridge's deadlines: the default ones, but a proxy that went away isn't waited for, since the next
    /// look tries again.</summary>
    private static readonly ProxyControlTiming Timing = ProxyControlTiming.Default with { Restart = TimeSpan.Zero };

    /// <summary>The most a look reads from one stream, so the others and the input get theirs.</summary>
    private const int MaxReadsPerLook = 256;

    /// <summary>The most held requests kept for their end lines per session, while only showing.</summary>
    private const int MaxHeldShown = 1024;

    private readonly Dictionary<string, WatchedSession> _sessions = new(StringComparer.Ordinal);

    /// <summary>The open asks not answered yet, the one on screen included.</summary>
    private readonly List<WatchedAsk> _waiting = [];

    /// <summary>The sessions whose stream ended, and why, said and acted on at the next look.</summary>
    private readonly List<(WatchedSession Session, string Reason)> _lost = [];

    private EgressTarget? _target;
    private InputLines? _input;
    private bool _asking;

    /// <summary>Whether every decision gets a line (--verbose), not only those <see cref="WatchLines.IsWorthShowing"/>
    /// picks.</summary>
    private bool _verbose;

    /// <summary>Whether an ask shown rings the bell and sends a desktop notification: only while asking, without
    /// --no-notify.</summary>
    private bool _notify;

    /// <summary>When the last notification was sent, on the clock; null before the first.</summary>
    private long? _notifiedAt;

    /// <summary>The ask on screen, open or ended, which the next line is for; null when none is. Only a line the user
    /// typed takes it off.</summary>
    private WatchedAsk? _shown;

    /// <summary>When <see cref="_shown"/> was shown, on the clock: a line read before, or within
    /// <see cref="AnswerGuard"/> after, is never applied to it.</summary>
    private long _shownAt;

    /// <summary>Whether lines that may have scrolled <see cref="_shown"/> off screen were written since it was shown
    /// or last recalled.</summary>
    private bool _scrolled;

    private long _order;

    /// <summary>Watches until SIGINT, SIGTERM or SIGHUP, or until stdin ends while it asks.</summary>
    /// <returns>0.</returns>
    /// <exception cref="PenException">Without --all, the start directory isn't a project.</exception>
    public int Run(WatchInvocation invocation)
    {
        using var signals = new StopSignals();
        return Watch(invocation, () => signals.Stopping);
    }

    /// <summary>Watches until <paramref name="stopping"/> says to stop, or until stdin ends while it asks.</summary>
    /// <returns>0.</returns>
    /// <exception cref="PenException">Without --all, the start directory isn't a project.</exception>
    internal int Watch(WatchInvocation invocation, Func<bool> stopping)
    {
        _target = ResolveTarget(invocation.All);
        _asking = !invocation.NoAsk && answers.IsTerminal;
        _notify = _asking && !invocation.NoNotify;
        _verbose = invocation.Verbose;
        if (!invocation.NoAsk && !answers.IsTerminal)
        {
            Out.Note("stdin isn't a terminal, so pen watch only shows: requests no rule allows are refused at once");
        }
        if (!_verbose)
            Out.Note("requests a rule lets through aren't shown: pen watch --verbose shows them");
        using var input = _asking ? InputLines.Start(answers.Input, clock) : null;
        _input = input;
        try
        {
            long? lastScan = null;
            while (!stopping())
            {
                FinishLost();
                if (lastScan is not { } last || clock.GetElapsedTime(last) >= ScanInterval)
                {
                    Scan(first: lastScan is null);
                    lastScan = clock.GetTimestamp();
                }
                var busy = false;
                foreach (var watched in _sessions.Values)
                    busy |= Read(watched);
                busy |= TakeInput();
                if (input is not null && input.HasEnded())
                {
                    Out.Note("stdin has ended, so pen watch has too");
                    break;
                }
                ExpireAsks();
                Remind();
                if (!busy)
                    Retry.Wait(Poll);
            }
        }
        finally
        {
            // Each closed bridge ends this watcher's asks at its proxy.
            foreach (var watched in _sessions.Values)
                watched.Dispose();
            _sessions.Clear();
        }
        return 0;
    }

    /// <summary>Resolves whose sessions pen watch watches: every project's with --all, otherwise the start
    /// directory's.</summary>
    /// <exception cref="PenException">Without --all, the start directory isn't a project.</exception>
    private EgressTarget ResolveTarget(bool all)
    {
        if (all)
            return new EgressTarget.Global(null);
        try
        {
            return new EgressTarget.InProject(Project.Resolve(startDir.Get(), host));
        }
        catch (PenException error)
        {
            throw new PenException(error.Message, error.ExitCode, error.Details,
                hint: "pen watch --all watches every project's sessions, from any directory");
        }
    }

    /// <summary>Looks for the running sessions: drops those that ended and subscribes to each that has no stream.
    /// </summary>
    /// <param name="first">Whether it's the first look, which says when there's no session yet.</param>
    private void Scan(bool first)
    {
        IReadOnlyList<SessionDir> running;
        try
        {
            running = (_target ?? throw new InvalidOperationException("no target")).FindRunningSessions(host);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A session dir went away under the look: the next one sees what's left.
            return;
        }
        var paths = running.Select(session => session.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var ended in _sessions.Values.Where(watched => !paths.Contains(watched.Session.Path)).ToList())
            Drop(ended);
        foreach (var session in running)
        {
            if (!_sessions.TryGetValue(session.Path, out var watched))
            {
                Dictionary<string, string> env;
                try
                {
                    env = session.ReadEnv();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                watched = new WatchedSession(session, env, host);
                _sessions.Add(session.Path, watched);
            }
            if (watched.Stream is null)
                TrySubscribe(watched);
        }
        if (first && running.Count == 0)
        {
            Out.Note(_target is EgressTarget.Global
                ? "no session is running yet: pen watch shows each one that starts"
                : "no session is running in this directory yet: pen watch shows each one that starts");
        }
    }

    /// <summary>Subscribes to <paramref name="watched"/>'s proxy, asking unless pen watch only shows; once its proxy
    /// has started, and saying a failure once until it succeeds.</summary>
    private void TrySubscribe(WatchedSession watched)
    {
        // The session starts its proxy after it's running: until then there's nothing to subscribe to.
        if (!File.Exists(watched.Session.ProxyStartedMarker))
            return;
        try
        {
            using var control = ProxyControl.ForSession(watched.Session, watched.Env, clock, Timing);
            watched.Attach(control.Subscribe(), _asking);
        }
        catch (PenException error)
        {
            if (!watched.FailureSaid)
            {
                Out.Warning(error.Message, hint: "pen watch tries again every few seconds");
                _scrolled = true;
            }
            watched.FailureSaid = true;
            return;
        }
        watched.FailureSaid = false;
        // While asking, what it does is said once the proxy answers the ask.
        if (!_asking)
        {
            Out.Note(DescribeWatching(watched));
            _scrolled = true;
        }
    }

    /// <summary>Says pen watch watches <paramref name="watched"/> on its current subscription, again if it had
    /// before, and how.</summary>
    /// <param name="watched">The session.</param>
    /// <param name="how">What it does there, after a colon, or empty.</param>
    private static string DescribeWatching(WatchedSession watched, string how = "")
    {
        var again = watched.Subscriptions > 1 ? " again" : "";
        return $"watching the session {watched.Session.Id} in {watched.Where}{again}{how}";
    }

    /// <summary>Stops watching a session that no longer runs, dropping its asks.</summary>
    private void Drop(WatchedSession watched)
    {
        _sessions.Remove(watched.Session.Path);
        var asks = watched.Asks.Values.ToList();
        watched.Dispose();
        if (watched.Subscriptions > 0)
        {
            Out.Note($"the session {watched.Session.Id} in {watched.Where} has ended");
            _scrolled = true;
        }
        // An ask of its that ended before is still on screen: nothing can be allowed or denied in it now.
        if (_shown is { } shown && shown.Session == watched)
            shown.SessionEnded = true;
        foreach (var ask in asks)
            EndAsk(ask, outcome: null, sessionEnded: true);
    }

    /// <summary>Says which streams ended since the last look, and ends their asks; nothing once pen watch is stopping,
    /// as Ctrl-C reaches the bridges too.</summary>
    private void FinishLost()
    {
        foreach (var (watched, reason) in _lost)
        {
            if (!_sessions.ContainsKey(watched.Session.Path))
                continue;
            var asks = watched.Asks.Values.ToList();
            var mode = watched.Mode;
            watched.Detach();
            Out.Note($"the connection to the proxy of the session {watched.Session.Id} ended ({reason})" +
                (mode == WatchMode.Asking ? ", and its asks with it" : ""),
                hint: "pen watch watches it again once its proxy answers");
            _scrolled = true;
            foreach (var ask in asks)
                EndAsk(ask, outcome: null, sessionEnded: false);
        }
        _lost.Clear();
    }

    /// <summary>Reads what <paramref name="watched"/>'s stream has, up to <see cref="MaxReadsPerLook"/>, without
    /// waiting.</summary>
    /// <returns>Whether anything came.</returns>
    private bool Read(WatchedSession watched)
    {
        if (watched.Stream is not { } stream || _lost.Exists(lost => lost.Session == watched))
            return false;
        for (var count = 0; count < MaxReadsPerLook; count++)
        {
            switch (stream.Read(TimeSpan.Zero))
            {
                case ProxyStreamRead.Idle:
                    return count > 0;
                case ProxyStreamRead.Event { Body: var body }:
                    OnEvent(watched, stream, body);
                    break;
                case ProxyStreamRead.Dropped { Count: var dropped }:
                    Out.Warning($"{dropped} events of the session {watched.Session.Id} were lost: pen watch read " +
                        "them too slowly");
                    _scrolled = true;
                    break;
                case ProxyStreamRead.Reply reply:
                    OnReply(watched, reply);
                    break;
                case ProxyStreamRead.Ended { Reason: var reason }:
                    _lost.Add((watched, reason));
                    return true;
            }
        }
        return true;
    }

    private void OnEvent(WatchedSession watched, ProxyEventStream stream, ProxyEvent body)
    {
        switch (body)
        {
            case EgressDecided decided:
                // Routine allows would bury an ask on screen and its choices.
                if (!_verbose && !WatchLines.IsWorthShowing(decided))
                    break;
                Out.WriteStdout(WatchLines.FormatDecision(watched.Label, decided) + "\n");
                _scrolled = true;
                break;
            case EgressAsked asked:
                OnAsked(watched, stream, asked);
                break;
            case EgressAskEnded ended:
                OnAskEnded(watched, ended);
                break;
        }
    }

    private void OnAsked(WatchedSession watched, ProxyEventStream stream, EgressAsked asked)
    {
        switch (watched.Mode)
        {
            case WatchMode.Showing:
                if (watched.Held.Count < MaxHeldShown)
                    watched.Held[asked.Id] = asked;
                Out.WriteStdout(WatchLines.FormatHeld(watched.Label, asked) + "\n");
                _scrolled = true;
                break;
            case WatchMode.AwaitingAsking:
                // Before the proxy's list: the list says which asks are open, and one it leaves out has ended.
                break;
            case WatchMode.Asking:
                var listed = watched.TakeAsk();
                if (watched.Asks.ContainsKey(asked.Id))
                    break;
                var ask = new WatchedAsk(watched, stream, asked, ++_order, clock.GetTimestamp(), listed);
                watched.Asks[asked.Id] = ask;
                _waiting.Add(ask);
                // Never in place of the ask on screen, even an ended one: the next line the user types is for it.
                if (_shown is { } shown)
                    Out.Note($"{CountWaiting()} more waiting behind {WatchLines.FormatRequest(shown.Asked)}");
                else
                    ShowNext();
                break;
        }
    }

    private void OnAskEnded(WatchedSession watched, EgressAskEnded ended)
    {
        if (watched.Mode == WatchMode.Showing)
        {
            if (watched.Held.Remove(ended.Id, out var asked))
            {
                Out.WriteStdout(WatchLines.FormatAskEnded(watched.Label, asked, ended) + "\n");
                _scrolled = true;
            }
            return;
        }
        if (watched.Asks.TryGetValue(ended.Id, out var ask))
            EndAsk(ask, ended.Outcome, sessionEnded: false);
    }

    private void OnReply(WatchedSession watched, ProxyStreamRead.Reply reply)
    {
        var id = watched.Session.Id;
        // Every reply but an answer's acceptance writes a line.
        _scrolled |= reply.Body is not ControlReply.Answered;
        switch (reply.Request, reply.Body)
        {
            case (ControlRequest.Ask, ControlReply.Asking { Listed: var listed }):
                watched.StartAsking(listed);
                Out.Note(DescribeWatching(watched, ": requests no rule allows wait for an answer"));
                break;
            case (ControlRequest.Ask, ControlReply.Error { Code: ControlErrors.Malformed }):
                watched.ShowOnly();
                Out.Note(DescribeWatching(watched, ", only showing: its proxy can't hold requests"),
                    hint: "it's from an older Pen: a session started with this one can be answered");
                break;
            case (ControlRequest.Ask, ControlReply.Error { Code: ControlErrors.NoEgress }):
                watched.ShowOnly();
                Out.Note(DescribeWatching(watched, ", only showing: its proxy serves no egress"));
                break;
            case (ControlRequest.Ask, ControlReply.Error error):
                watched.ShowOnly();
                Out.Warning(DescribeWatching(watched, $", only showing: its proxy refused to ask: " +
                    $"{Out.Field(error.Message)} ({Out.Field(error.Code)})"));
                break;
            case (ControlRequest.Answer answer, ControlReply.Answered):
                watched.Answering.Remove(answer.Id);
                break;
            case (ControlRequest.Answer answer, ControlReply.Error error):
                var what = watched.Answering.Remove(answer.Id, out var asked)
                    ? WatchLines.FormatRequest(asked)
                    : $"ask {answer.Id}";
                if (error.Code == ControlErrors.AskEnded)
                {
                    Out.Note($"{what} in the session {id} was decided before the answer came");
                }
                else
                {
                    Out.Warning($"the proxy of the session {id} refused the answer for {what}: " +
                        $"{Out.Field(error.Message)} ({Out.Field(error.Code)})");
                }
                break;
            default:
                Out.Warning($"the proxy of the session {id} sent an unexpected reply");
                break;
        }
    }

    /// <summary>Ends <paramref name="ask"/>, saying how when it's on screen, where it stays until the next line read.
    /// </summary>
    /// <param name="ask">The ask.</param>
    /// <param name="outcome">What ended it; null when its stream or its session ended under it.</param>
    /// <param name="sessionEnded">Whether its session has ended, so nothing can be allowed or denied in it.</param>
    private void EndAsk(WatchedAsk ask, AskOutcome? outcome, bool sessionEnded)
    {
        if (ask.HasEnded)
            return;
        ask.HasEnded = true;
        ask.Outcome = outcome;
        ask.SessionEnded = sessionEnded;
        ask.Session.Asks.Remove(ask.Asked.Id);
        _waiting.Remove(ask);
        if (ask != _shown)
            return;
        var keys = ListChoicesToSave(ask);
        Out.Ask(WatchLines.FormatRequest(ask.Asked), [WatchLines.DescribeEnd(outcome)],
            hint: keys.Count > 0
                ? $"[{string.Join('/', keys)}] still saves a rule for the next try; ⏎ moves on"
                : "⏎ moves on");
    }

    /// <summary>Ends the asks whose end never came (their event lost) once they're well past their deadline, as the
    /// proxy has by then.</summary>
    /// <remarks>Each counts from when pen watch took it, by the proxy's hold, so a proxy clock that doesn't agree with
    /// the host's ends none early; nor does a listed one, which opened before pen watch took it.</remarks>
    private void ExpireAsks()
    {
        foreach (var ask in _sessions.Values.SelectMany(watched => watched.Asks.Values).ToList())
        {
            if (clock.GetElapsedTime(ask.ReceivedAt) > ask.Hold + EndGrace)
                EndAsk(ask, AskOutcome.Timeout, sessionEnded: false);
        }
    }

    /// <summary>Shows the oldest ask waiting, unless one is on screen, open or ended.</summary>
    private void ShowNext()
    {
        if (_shown is not null)
            return;
        var next = _waiting.OrderBy(ask => ask.Asked.Time).ThenBy(ask => ask.Order).FirstOrDefault();
        if (next is null)
            return;
        _shown = next;
        Show(next);
        _shownAt = clock.GetTimestamp();
        _scrolled = false;
    }

    /// <summary>Names the ask on screen again, and the lines that answer it, if lines were written since it was shown
    /// or last named, as decisions may scroll it off screen.</summary>
    /// <remarks>It never changes which ask a line is for, nor when it was shown.</remarks>
    private void Remind()
    {
        if (!_scrolled)
            return;
        _scrolled = false;
        if (_shown is not { } ask)
            return;
        Out.Ask($"{(ask.HasEnded ? "ended" : "waiting")}: {WatchLines.FormatRequest(ask.Asked)} " +
            $"[{string.Join('/', ListKeys(ask))}]");
    }

    /// <summary>Counts the open asks waiting behind the one on screen.</summary>
    private int CountWaiting() => _waiting.Count(ask => ask != _shown);

    /// <summary>Shows <paramref name="ask"/>: its session, its request, the time left, how many more wait, and what
    /// each answer does.</summary>
    private void Show(WatchedAsk ask)
    {
        var asked = ask.Asked;
        var more = CountWaiting();
        // The host once, on a line of its own, and every other line short, so a narrow terminal wraps none of them.
        var headline = $"{WatchLines.FormatTime(asked.Time)}  {WatchLines.FormatRequest(asked)}";
        var from = $"from the session {ask.Session.Session.Id} in {ask.Session.Where}, {DescribeTimeLeft(ask)}" +
            (more > 0 ? $", {more} more waiting" : "");
        Out.Ask(headline, [from, .. WatchLines.FormatChoices(EgressGrants.IsGrantable(asked.Host),
            hasProject: ask.Session.ProjectDir is not null, host.Display(host.UserConfigPath))]);
        Notify(ask);
    }

    /// <summary>Rings the terminal's bell and sends a desktop notification for <paramref name="ask"/>, shown just now,
    /// unless notifying is off or the last one was sent within <see cref="NotifyInterval"/>.</summary>
    /// <remarks>It names only the session's project: never the host or anything else the agent chose, which a banner
    /// may cut short, so the user reads the request in full on the terminal.</remarks>
    private void Notify(WatchedAsk ask)
    {
        if (!_notify)
            return;
        if (_notifiedAt is { } last && clock.GetElapsedTime(last) < NotifyInterval)
            return;
        _notifiedAt = clock.GetTimestamp();
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(ask.Session.ProjectDir ?? ""));
        var project = name.Length > 0 ? OutputStyle.FormatNotificationName(name) : "";
        var where = project.Length > 0 ? project : "a session";
        Out.Notify(NotificationTitle, $"a request in {where} is waiting for an answer");
    }

    /// <summary>Says how long <paramref name="ask"/> is held for, never longer than it is.</summary>
    /// <remarks>A live ask counts down from when pen watch took it, as it opened. A listed one may have opened well
    /// before, so it's said by the proxy's deadline, as the proxy's clock gives it.</remarks>
    private string DescribeTimeLeft(WatchedAsk ask)
    {
        if (ask.Listed)
            return $"held until {WatchLines.FormatTime(ask.Asked.Deadline)}";
        var left = ask.Hold - clock.GetElapsedTime(ask.ReceivedAt);
        return $"{Math.Max(0, (int)Math.Ceiling(left.TotalSeconds))} s left";
    }

    /// <summary>Takes each line typed since the last look, as an answer for the ask on screen.</summary>
    /// <returns>Whether there was any.</returns>
    private bool TakeInput()
    {
        if (_input is null)
            return false;
        var took = false;
        while (_input.TryTake(out var line))
        {
            took = true;
            Answer(line);
        }
        return took;
    }

    /// <summary>Applies <paramref name="line"/> to the ask on screen, if it was read well after that ask was shown,
    /// and then shows the next one, unless a rule failed to save.</summary>
    private void Answer(InputLine line)
    {
        var text = line.Text.Trim().ToLowerInvariant();
        if (_shown is not { } ask)
        {
            if (text.Length > 0)
                Out.Note("nothing is waiting for an answer");
            return;
        }
        // Typed for something shown before, before anything was, or as this ask appeared: never this ask's answer.
        if (clock.GetElapsedTime(_shownAt, line.ReadAt) <= AnswerGuard)
        {
            Out.Note($"dropped a key pressed before or as {WatchLines.FormatRequest(ask.Asked)} was shown: " +
                "press it again");
            return;
        }
        if (ParseAnswer(text, ask) is not { } answer)
        {
            Out.Note(DescribeAnswers(ask));
            return;
        }
        var done = ask.HasEnded
            ? AnswerEnded(ask, answer)
            : answer switch
            {
                WatchAnswer.Once => AnswerProxy(ask, AskVerdict.Once),
                WatchAnswer.Refuse => AnswerProxy(ask, AskVerdict.Refuse),
                WatchAnswer.Session => Grant(ask, GrantKind.Allow, out _),
                WatchAnswer.Deny => Grant(ask, GrantKind.Deny, out _),
                WatchAnswer.Project => SaveToProject(ask, out _),
                _ => SaveGlobally(ask, out _),
            };
        // A rule that failed to save leaves the ask on screen for another answer.
        if (!done)
            return;
        _waiting.Remove(ask);
        _shown = null;
        ShowNext();
    }

    /// <summary>Applies <paramref name="answer"/> to <paramref name="ask"/>, which has ended: a rule is still saved
    /// for the agent's next try, while there's nothing left to let through or refuse.</summary>
    /// <returns>Whether the line is done with it: false when a rule failed to save.</returns>
    private bool AnswerEnded(WatchedAsk ask, WatchAnswer answer)
    {
        var request = WatchLines.FormatRequest(ask.Asked);
        var name = Out.Field(ask.Asked.Host);
        var id = ask.Session.Session.Id;
        switch (answer)
        {
            case WatchAnswer.Once:
                Out.Note($"nothing to let through: {request} is no longer held");
                return true;
            case WatchAnswer.Refuse:
                return true;
            case WatchAnswer.Session or WatchAnswer.Deny when ask.SessionEnded:
                Out.Note($"the session {id} has ended, so there's nothing to " +
                    $"{(answer == WatchAnswer.Session ? "allow" : "deny")} {name} in");
                return true;
            case WatchAnswer.Session when ask.Outcome == AskOutcome.Allowed:
                Out.Note($"a policy allows {name} in the session {id} already");
                return true;
            case WatchAnswer.Deny when ask.Outcome == AskOutcome.Denied:
                Out.Note($"a policy denies {name} in the session {id} already");
                return true;
            case WatchAnswer.Session or WatchAnswer.Project or WatchAnswer.Global when ask.Outcome == AskOutcome.Denied:
                Out.Note($"not saving {name}: a policy denies it in the session {id}, and a deny wins over every " +
                    "allow");
                return true;
        }
        bool denied;
        var saved = answer switch
        {
            WatchAnswer.Session => Grant(ask, GrantKind.Allow, out denied),
            WatchAnswer.Deny => Grant(ask, GrantKind.Deny, out denied),
            WatchAnswer.Project => SaveToProject(ask, out denied),
            _ => SaveGlobally(ask, out denied),
        };
        if (saved)
        {
            Out.Note(denied
                ? $"{request} is no longer held, and the deny still refuses the agent's next try"
                : $"{request} is no longer held: the rule applies from the agent's next try");
        }
        return saved;
    }

    /// <summary>Says which lines answer <paramref name="ask"/>, for a line that isn't one of them.</summary>
    private static string DescribeAnswers(WatchedAsk ask)
    {
        var choices = DescribeChoicesToSave(ask);
        if (ask.HasEnded)
            return choices.Length > 0 ? $"press {choices}, or Enter to move on" : "Enter moves on";
        return choices.Length > 0
            ? $"press o, {choices}, or Enter to refuse"
            : "press o, or Enter to refuse";
    }

    /// <summary>Lists the keys that answer <paramref name="ask"/>, for the reminder: o while it's open, those
    /// <see cref="DescribeChoicesToSave"/> names, then ⏎.</summary>
    private static List<string> ListKeys(WatchedAsk ask)
    {
        List<string> keys = ask.HasEnded ? [] : ["o"];
        keys.AddRange(ListChoicesToSave(ask));
        keys.Add("⏎");
        return keys;
    }

    /// <summary>Lists the answers that would still save a rule for <paramref name="ask"/>, as "s, p, g or d": those
    /// its host, its session and how it ended leave.</summary>
    /// <remarks>Once a policy has denied it, no allow is offered: a deny wins over every allow.</remarks>
    /// <returns>The list; empty when no rule can name its host or none would change anything.</returns>
    private static string DescribeChoicesToSave(WatchedAsk ask)
    {
        var letters = ListChoicesToSave(ask);
        return letters.Count switch
        {
            0 => "",
            1 => letters[0],
            _ => $"{string.Join(", ", letters[..^1])} or {letters[^1]}",
        };
    }

    /// <summary>Lists the letters <see cref="DescribeChoicesToSave"/> names, in order.</summary>
    private static List<string> ListChoicesToSave(WatchedAsk ask)
    {
        List<string> letters = [];
        if (!EgressGrants.IsGrantable(ask.Asked.Host))
            return letters;
        var denied = ask.Outcome == AskOutcome.Denied;
        if (!ask.SessionEnded && ask.Outcome != AskOutcome.Allowed && !denied)
            letters.Add("s");
        if (ask.Session.ProjectDir is not null && !denied)
            letters.Add("p");
        if (!denied)
            letters.Add("g");
        if (!ask.SessionEnded && !denied)
            letters.Add("d");
        return letters;
    }

    /// <summary>Reads an answer: o, s, p, g, d or an empty line (Enter), among those <paramref name="ask"/> offers.
    /// </summary>
    /// <returns>The answer, or null when the line isn't one of them.</returns>
    private static WatchAnswer? ParseAnswer(string text, WatchedAsk ask)
    {
        var grantable = EgressGrants.IsGrantable(ask.Asked.Host);
        return text switch
        {
            "" => WatchAnswer.Refuse,
            "o" => WatchAnswer.Once,
            "s" when grantable => WatchAnswer.Session,
            "p" when grantable && ask.Session.ProjectDir is not null => WatchAnswer.Project,
            "g" when grantable => WatchAnswer.Global,
            "d" when grantable => WatchAnswer.Deny,
            _ => null,
        };
    }

    /// <summary>Lets <paramref name="ask"/>'s requests through once or refuses them, on the stream it came on.
    /// </summary>
    /// <remarks>A stream that has ended drops what's sent on it, and its proxy refused what the ask held, even when
    /// pen watch hasn't said so yet.</remarks>
    /// <returns>True: the ask is answered, or there's nothing left to answer.</returns>
    internal static bool AnswerProxy(WatchedAsk ask, AskVerdict verdict)
    {
        var request = WatchLines.FormatRequest(ask.Asked);
        if (ask.HasEnded || ask.Session.Stream != ask.Stream || ask.Stream.HasEnded)
        {
            Out.Note(verdict == AskVerdict.Once
                ? $"nothing to let through: {request} is no longer held"
                : $"nothing to refuse: {request} is no longer held");
            return true;
        }
        ask.Session.Answering[ask.Asked.Id] = ask.Asked;
        ask.Stream.Send(new ControlRequest.Answer(ask.Asked.Id, verdict));
        Out.Note(verdict == AskVerdict.Once ? $"letting {request} through once" : $"refusing {request}");
        return true;
    }

    /// <summary>Allows or denies <paramref name="ask"/>'s host in its session alone, until it ends.</summary>
    /// <param name="ask">The ask.</param>
    /// <param name="kind">Allow or deny.</param>
    /// <param name="denied">Whether it's an allow a deny in the session's config files still wins over.</param>
    /// <returns>Whether it was saved: the session's proxy applies it now, or once it picks it up.</returns>
    private bool Grant(WatchedAsk ask, GrantKind kind, out bool denied)
    {
        denied = false;
        var name = Out.Field(ask.Asked.Host);
        var id = ask.Session.Session.Id;
        var result = new SessionAclUpdater(host, catalog, clock).Grant(ask.Session.Session, ask.Asked.Host, kind);
        var verb = kind == GrantKind.Allow ? "allow" : "deny";
        if (result is AclUpdateResult.Failed { Written: false, Reason: var reason, Hint: var hint })
        {
            Out.Error($"couldn't {verb} {name} in the session {id}: {reason}", hint: hint);
            return false;
        }
        denied = kind == GrantKind.Allow && WarnIfDenied(ask, ask.Session.ProjectDir);
        Out.Note(denied
            ? $"added {name} to what the session {id} allows until it ends, but a deny still wins over it"
            : $"{(kind == GrantKind.Allow ? "allowed" : "denied")} {name} in the session {id} until it ends");
        if (result is AclUpdateResult.Failed { Reason: var unapplied, Hint: var advice })
        {
            Out.Error($"couldn't apply it to the running session {ask.Session.Session.ComposeProject}: {unapplied}",
                hint: advice ?? "it's saved: the session's proxy applies it once it restarts");
        }
        return true;
    }

    /// <summary>Adds <paramref name="ask"/>'s host to allow in its session's .pen/config.toml, approved, and applies
    /// it to that checkout's running sessions, as pen allow typed there does.</summary>
    /// <remarks>The checkout is the one the session recorded (its PROJECT_DIR), never pen watch's start directory,
    /// and only while that path is still that checkout of the project the session belongs to.</remarks>
    /// <param name="ask">The ask.</param>
    /// <param name="denied">Whether a deny in the user's or that checkout's config.toml still wins over it.</param>
    /// <returns>Whether it was saved.</returns>
    private bool SaveToProject(WatchedAsk ask, out bool denied)
    {
        denied = false;
        var name = ask.Asked.Host;
        var watched = ask.Session;
        if (watched.ProjectDir is not { } dir || !IsGrantableOrSay(name))
            return false;
        var refusal = $"not saving {Out.Field(name)}: {watched.Where} is no longer the checkout the session " +
            $"{watched.Session.Id} started in";
        const string Advice = "s allows it in the session, and pen allow, run in the checkout, saves it there";
        Project project;
        try
        {
            project = Project.Resolve(dir, host);
        }
        catch (PenException error)
        {
            Out.Error($"{refusal}: {error.Message}", hint: Advice);
            return false;
        }
        if (project.Key != watched.Session.ProjectKey || project.Dir != dir)
        {
            Out.Error(refusal, hint: Advice);
            return false;
        }
        try
        {
            var target = new EgressTarget.InProject(project);
            var addition = AllowCommand.AddAllowed(host, target, [name], catalog);
            var where = Out.Field(host.Display(project.ProjectConfigPath));
            EgressMessages.WriteAdded(addition with { Where = where }, [name]);
            denied = WarnIfDenied(ask, project.Dir);
            target.ApplyToRunningSessions(host, new SessionAclUpdater(host, catalog, clock), $" in {watched.Where}");
            return true;
        }
        catch (Exception error) when (error is PenException or IOException or UnauthorizedAccessException)
        {
            Out.Error($"couldn't save {Out.Field(name)} for the checkout of the session {watched.Session.Id}: " +
                Out.Describe(error));
            return false;
        }
    }

    /// <summary>Adds <paramref name="ask"/>'s host to allow in the user's config.toml and applies it to every
    /// project's running sessions, as pen allow --global does.</summary>
    /// <param name="ask">The ask.</param>
    /// <param name="denied">Whether a deny in the user's or the asking session's config.toml still wins over it.
    /// </param>
    /// <returns>Whether it was saved.</returns>
    private bool SaveGlobally(WatchedAsk ask, out bool denied)
    {
        denied = false;
        var name = ask.Asked.Host;
        if (!IsGrantableOrSay(name))
            return false;
        try
        {
            var target = new EgressTarget.Global(null);
            var addition = AllowCommand.AddAllowed(host, target, [name], catalog);
            EgressMessages.WriteAdded(addition, [name]);
            denied = WarnIfDenied(ask, ask.Session.ProjectDir);
            target.ApplyToRunningSessions(host, new SessionAclUpdater(host, catalog, clock));
            return true;
        }
        catch (Exception error) when (error is PenException or IOException or UnauthorizedAccessException)
        {
            Out.Error($"couldn't save {Out.Field(name)} to {host.Display(host.UserConfigPath)}: " +
                Out.Describe(error));
            return false;
        }
    }

    /// <summary>Refuses <paramref name="name"/> unless it's one exact host name, the only kind an answer may save.
    /// </summary>
    /// <returns>Whether it is.</returns>
    private static bool IsGrantableOrSay(string name)
    {
        if (EgressGrants.IsGrantable(name))
            return true;
        Out.Error($"not saving {Out.Field(name)}: it isn't one host's domain name");
        return false;
    }

    /// <summary>Warns, as pen allow does, when a deny in the user's config.toml or the one in
    /// <paramref name="projectDir"/>'s .pen/ covers <paramref name="ask"/>'s host.</summary>
    /// <returns>Whether one does, so it still wins over an allow.</returns>
    private bool WarnIfDenied(WatchedAsk ask, string? projectDir)
    {
        var penDir = projectDir is null ? null : Path.Combine(projectDir, ".pen");
        var penWhere = penDir is null ? "" : host.Display(Path.Combine(penDir, ConfigLoader.FileName));
        return AllowCommand.WarnIfDenied(host, catalog, penDir, penWhere, [ask.Asked.Host]);
    }

    /// <summary>An answer to an ask.</summary>
    private enum WatchAnswer
    {
        /// <summary>o: let its requests through, changing nothing.</summary>
        Once,

        /// <summary>An empty line (Enter): refuse its requests.</summary>
        Refuse,

        /// <summary>s: allow the host in the session until it ends.</summary>
        Session,

        /// <summary>p: add the host to allow in the session's .pen/config.toml.</summary>
        Project,

        /// <summary>g: add the host to allow in the user's config.toml.</summary>
        Global,

        /// <summary>d: deny the host in the session until it ends.</summary>
        Deny,
    }
}
