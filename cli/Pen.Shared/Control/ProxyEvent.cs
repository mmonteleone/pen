using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>A domain event: something the proxy decided or did, published as data for subscribers.</summary>
/// <remarks>Hostnames and paths in events are the agent's: pen escapes them when printing.</remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(PolicyApplied), "policy-applied")]
[JsonDerivedType(typeof(EgressDecided), "egress")]
[JsonDerivedType(typeof(SnapshotIncomplete), "snapshot-incomplete")]
[JsonDerivedType(typeof(GitChangeRefused), "git-change-refused")]
[JsonDerivedType(typeof(GitMovedAside), "git-moved-aside")]
[JsonDerivedType(typeof(GitNotMovedAside), "git-not-moved-aside")]
[JsonDerivedType(typeof(ProtectLost), "protect-lost")]
[JsonDerivedType(typeof(EgressAsked), "egress-asked")]
[JsonDerivedType(typeof(EgressAskEnded), "egress-ask-ended")]
internal abstract record ProxyEvent;

/// <summary>A new egress policy is in force.</summary>
/// <param name="Revision">Its revision.</param>
internal sealed record PolicyApplied(long Revision) : ProxyEvent;

/// <summary>The egress proxy decided on a request for a destination.</summary>
/// <remarks>A request refused before the policy saw it (<see cref="EgressReason.Malformed"/> or
/// <see cref="EgressReason.Unsupported"/>) reports what could be read of it, which may be nothing.</remarks>
/// <param name="Time">When it decided.</param>
/// <param name="Client">The client's IP address.</param>
/// <param name="Method">The request's method, such as CONNECT or GET: at most 32 characters of visible ASCII.
/// </param>
/// <param name="Host">The host the agent asked for: lowercased and without its trailing dot when it's a name, and
/// otherwise as sent, or the whole request target when the request was refused before the policy saw it; at most
/// 256 characters, each byte that isn't visible ASCII as <c>?</c>.</param>
/// <param name="Port">The port it asked for, or 0 when that isn't known.</param>
/// <param name="Decision">Whether the request went through.</param>
/// <param name="Reason">Why.</param>
/// <param name="HeldMilliseconds">How long the request waited on an ask (<see cref="EgressAsked"/>) before it was
/// decided, at least 1 when it waited at all. Written only when not zero, as <see cref="GitMovedAside"/>'s
/// <c>DirectoryMoved</c> is.</param>
internal sealed record EgressDecided(
    DateTimeOffset Time,
    string Client,
    string Method,
    string Host,
    int Port,
    EgressOutcome Decision,
    EgressReason Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long HeldMilliseconds = 0)
    : ProxyEvent;

/// <summary>The egress proxy holds requests for a host no rule allows, until an answer, a policy, the deadline or the
/// last asker leaving decides them (<see cref="EgressAskEnded"/>). Requests for the same host and port share one ask.
/// </summary>
/// <param name="Id">The ask's id, unique within the proxy's run, for <see cref="ControlRequest.Answer"/>.</param>
/// <param name="Time">When it opened.</param>
/// <param name="Client">The first held request's client address.</param>
/// <param name="Method">The first held request's method, as <see cref="EgressDecided"/> reports it.</param>
/// <param name="Host">The normalized host name the requests ask for.</param>
/// <param name="Port">The port they ask for.</param>
/// <param name="Deadline">When the ask ends unanswered, refusing what it holds.</param>
internal sealed record EgressAsked(
    long Id, DateTimeOffset Time, string Client, string Method, string Host, int Port, DateTimeOffset Deadline)
    : ProxyEvent;

/// <summary>An ask has ended: what it held is decided, and each held request's <see cref="EgressDecided"/> follows.
/// </summary>
/// <param name="Id">The ask's id.</param>
/// <param name="Time">When it ended.</param>
/// <param name="Outcome">What ended it.</param>
internal sealed record EgressAskEnded(long Id, DateTimeOffset Time, AskOutcome Outcome) : ProxyEvent;

/// <summary>
/// The git filter's patience ran out reading a file Git replaces by rename: the file still didn't look whole, or kept
/// changing while it was read, and the filter went on with what it found.
/// </summary>
/// <param name="Time">When the patience ran out.</param>
/// <param name="Export">The export's root, as the proxy container sees it.</param>
/// <param name="Path">The file's path relative to <paramref name="Export"/>, with '/' between names.</param>
/// <param name="WaitedMilliseconds">How long the lookup kept reading it.</param>
internal sealed record SnapshotIncomplete(DateTimeOffset Time, string Export, string Path, long WaitedMilliseconds)
    : ProxyEvent;

/// <summary>The git filter refused a change the agent asked for, by its export's rules.</summary>
/// <param name="Time">When it refused.</param>
/// <param name="Export">The export's root, as the proxy container sees it.</param>
/// <param name="Operation">What the agent asked for.</param>
/// <param name="Path">The path refused, relative to <paramref name="Export"/>, with '/' between names; empty for the
/// root.</param>
/// <param name="Reason">Why, worded to follow the path.</param>
internal sealed record GitChangeRefused(
    DateTimeOffset Time, string Export, GitChange Operation, string Path, string Reason) : ProxyEvent;

/// <summary>
/// The working-tree watcher found a .git, in any spelling, that the session didn't start with and that isn't the
/// repository's own, and moved it aside under a name Git doesn't look for, so Git on the host never finds it; or found
/// a directory laid out as a git dir, and moved its HEAD aside, so Git doesn't take the directory for one.
/// </summary>
/// <param name="Time">When it moved it.</param>
/// <param name="Tree">The working tree's root, as the proxy container sees it.</param>
/// <param name="Path">Where the .git (or HEAD) was, relative to <paramref name="Tree"/>, with '/' between names. A
/// path that isn't UTF-8, or starts with a double quote, is between double quotes as Git quotes one: each byte that
/// isn't UTF-8 and each control character as a backslash and three octal digits, and a backslash or double quote after
/// a backslash.</param>
/// <param name="MovedTo">Where it is now, in the same form: in the same directory, so renaming it back restores it.
/// </param>
/// <param name="DirectoryMoved">Whether the directory it was in had been moved by the time it was moved aside, to
/// where the watcher couldn't name: <paramref name="Path"/> and <paramref name="MovedTo"/> are where it was found,
/// and neither may lead to it now. Written only when true, so a Pen that doesn't know it reads every other event:
/// its reader disallows unknown members, so it skips only a marked line, and that move is missing from its listing.
/// </param>
internal sealed record GitMovedAside(
    DateTimeOffset Time,
    string Tree,
    string Path,
    string MovedTo,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DirectoryMoved = false)
    : ProxyEvent;

/// <summary>The working-tree watcher found a .git (or a git dir layout's HEAD) it would move aside, but couldn't: it's
/// still there, and the watcher keeps trying. Published once each time one first can't be moved.</summary>
/// <param name="Time">When moving it failed.</param>
/// <param name="Tree">The working tree's root, as the proxy container sees it.</param>
/// <param name="Path">Where the .git is, relative to <paramref name="Tree"/>, in <see cref="GitMovedAside"/>'s form.
/// </param>
/// <param name="Reason">Why, worded to follow the path.</param>
internal sealed record GitNotMovedAside(DateTimeOffset Time, string Tree, string Path, string Reason) : ProxyEvent;

/// <summary>
/// A path the session protects lost its protection while the agent ran: the mount on it, or on a directory above it
/// bound over itself, isn't on top there any more in the agent's mount namespace (the host replaced, removed or renamed
/// it, or a directory above it). pen-proxy has it protected again once something pen-mount protects is there, but a
/// file or directory the agent opened in the meantime stays writable to it, so the session's end lists the path.
/// A loss while pen-proxy was restarting is published by its next run. Published once for each path in a session, or
/// in each run of pen-proxy where it couldn't keep its record of what earlier runs published.
/// </summary>
/// <param name="Time">When pen-proxy found it lost.</param>
/// <param name="Tree">The project dir, as the proxy container sees it.</param>
/// <param name="Path">The protected path, relative to <paramref name="Tree"/>, with '/' between names, as proxy.json
/// gives it; a directory's without a trailing '/'.</param>
/// <param name="Reason">What pen-proxy found at the path then.</param>
internal sealed record ProtectLost(DateTimeOffset Time, string Tree, string Path, ProtectLoss Reason) : ProxyEvent;
