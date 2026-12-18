using Pen.Platform;
using Pen.Sessions;
using Pen.Shared.Control;

namespace Pen.Commands;

/// <summary>A running session pen watch watches: its subscription to the proxy's events, if it has one, and what
/// that subscription carried.</summary>
/// <remarks>A subscription that asks takes asks only from the proxy's <see cref="ControlReply.Asking"/> on, as
/// <see cref="ControlRequest.Ask"/> says: those listed right after it and those that open later.</remarks>
internal sealed class WatchedSession : IDisposable
{
    /// <summary>Starts watching <paramref name="session"/>, which has no subscription yet.</summary>
    /// <param name="session">The session.</param>
    /// <param name="env">The env it started with, from its session.env.</param>
    /// <param name="host">The host user's environment, for showing paths.</param>
    public WatchedSession(SessionDir session, IReadOnlyDictionary<string, string> env, HostEnv host)
    {
        Session = session;
        Env = env;
        ProjectDir = env.TryGetValue("PROJECT_DIR", out var dir) && dir.Length > 0 ? dir : null;
        var name = ProjectDir is null ? session.ProjectKey : Path.GetFileName(ProjectDir);
        Label = $"{session.Id}  {Out.Field(name)}";
        Where = ProjectDir is null ? session.ProjectKey : Out.Field(host.Display(ProjectDir));
    }

    public SessionDir Session { get; }

    /// <summary>Gets the env the session started with.</summary>
    public IReadOnlyDictionary<string, string> Env { get; }

    /// <summary>Gets the directory the session started in, as its session.env recorded it; null when it didn't.
    /// </summary>
    public string? ProjectDir { get; }

    /// <summary>Gets how pen watch's lines name the session: its ID and its directory's name, escaped.</summary>
    public string Label { get; }

    /// <summary>Gets where the session runs, as messages show it, escaped.</summary>
    public string Where { get; }

    /// <summary>Gets the current subscription's stream; null while there's none.</summary>
    public ProxyEventStream? Stream { get; private set; }

    /// <summary>Gets what the current subscription does.</summary>
    public WatchMode Mode { get; private set; }

    /// <summary>Gets how many times pen watch has subscribed to the session's proxy.</summary>
    public int Subscriptions { get; private set; }

    /// <summary>Gets or sets whether a failure to subscribe has been said since the last subscription.</summary>
    public bool FailureSaid { get; set; }

    /// <summary>Gets the asks open on the current subscription, by id, while it asks.</summary>
    public Dictionary<long, WatchedAsk> Asks { get; } = [];

    /// <summary>Gets the asks the current subscription showed held, by id, while it only shows, for their end lines.
    /// </summary>
    public Dictionary<long, EgressAsked> Held { get; } = [];

    /// <summary>Gets the asks answered on the current subscription whose reply hasn't come yet, by id.</summary>
    public Dictionary<long, EgressAsked> Answering { get; } = [];

    /// <summary>Takes <paramref name="stream"/> as the current subscription, sending
    /// <see cref="ControlRequest.Ask"/> on it when <paramref name="ask"/>.</summary>
    public void Attach(ProxyEventStream stream, bool ask)
    {
        Stream = stream;
        Subscriptions++;
        Mode = ask ? WatchMode.AwaitingAsking : WatchMode.Showing;
        if (ask)
            stream.Send(new ControlRequest.Ask());
    }

    /// <summary>Goes on with the current subscription only showing: the proxy holds nothing for it.</summary>
    public void ShowOnly() => Mode = WatchMode.Showing;

    /// <summary>Gets how many of the asks the proxy listed after its <see cref="ControlReply.Asking"/> are still to
    /// come.</summary>
    public int ListedToCome { get; private set; }

    /// <summary>Takes the asks the proxy lists from now on.</summary>
    /// <param name="listed">How many it lists, from its <see cref="ControlReply.Asking"/>.</param>
    public void StartAsking(int listed)
    {
        Mode = WatchMode.Asking;
        ListedToCome = Math.Max(0, listed);
    }

    /// <summary>Counts an ask the subscription carried while it asks.</summary>
    /// <returns>Whether it's one the proxy listed: an ask opened before this subscription asked.</returns>
    public bool TakeAsk()
    {
        if (ListedToCome == 0)
            return false;
        ListedToCome--;
        return true;
    }

    /// <summary>Closes the current subscription, which ends its asks at the proxy, and forgets what it carried.
    /// </summary>
    public void Detach()
    {
        Stream?.Dispose();
        Stream = null;
        ListedToCome = 0;
        Asks.Clear();
        Held.Clear();
        Answering.Clear();
    }

    public void Dispose() => Detach();
}

/// <summary>What a session's subscription does.</summary>
internal enum WatchMode
{
    /// <summary>It only shows: it never asked, or its proxy can't hold requests.</summary>
    Showing,

    /// <summary>It sent an ask and waits for the proxy's <see cref="ControlReply.Asking"/>; asks it carries until
    /// then aren't taken.</summary>
    AwaitingAsking,

    /// <summary>It asks: the proxy holds requests no rule allows until an answer.</summary>
    Asking,
}
