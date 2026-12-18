using System.Diagnostics.CodeAnalysis;
using Pen.Platform;
using Pen.Sessions;
using Pen.Shared.Control;
using Pen.Tools;

namespace Pen.Egress;

/// <summary>
/// Applies the current config files to a running session: rewrites the policy in its proxy.json and has its proxy put
/// it in force over the control channel (<see cref="ProxyControl"/>).
/// </summary>
/// <param name="host">The host user's environment.</param>
/// <param name="catalog">The recipes the config files' tools come from.</param>
/// <param name="clock">The clock the waits for another pen allow or pen deny and for the proxy are timed by.</param>
/// <remarks>
/// <para>Of its project's config, only the domains the trust gate lets through count; the tools' domains are the
/// ones it started with (tool-domains), so a tools entry added to .pen/ since adds nothing. The deny lists count in
/// full, and so do the hosts the session alone allows or denies (egress-grants), which pen watch's answers add.</para>
/// <para>The session's acl.lock is held from reading the config files until the proxy has applied the policy, so
/// another pen allow or pen deny can't come between: each takes the next revision, and whichever applies last read
/// the config last. Only these take it, one session at a time, so it can't deadlock with a session, pen sign or pen
/// clean.</para>
/// <para>proxy.json is written before the policy is sent, so a proxy that starts or restarts meanwhile starts from the
/// new policy. If sending fails, proxy.json holds the new policy while the proxy may still enforce the old one, so pen
/// ps and the session-end lines report the new one until an apply succeeds.</para>
/// </remarks>
internal sealed class SessionAclUpdater(HostEnv host, RecipeCatalog catalog, TimeProvider clock)
{
    /// <summary>How long to wait for another pen allow or pen deny applying to the same session.</summary>
    private static readonly TimeSpan AclLockWait = TimeSpan.FromSeconds(60);

    /// <summary>How long to wait between tries to take a session's acl.lock.</summary>
    private static readonly TimeSpan AclLockPoll = TimeSpan.FromMilliseconds(200);

    /// <summary>Applies the current config files to <paramref name="session"/>.</summary>
    /// <returns>Whether its proxy applied them, or why not.</returns>
    /// <remarks>While another pen allow or pen deny holds the session's acl.lock, says it's waiting.</remarks>
    public AclUpdateResult Update(SessionDir session)
    {
        try
        {
            return UpdateFromConfig(session, grant: null);
        }
        catch (Exception error) when (error is PenException or IOException or UnauthorizedAccessException)
        {
            // A file, a config file or docker failed under it: this session isn't updated, the others still are.
            return new AclUpdateResult.Failed(Out.Describe(error));
        }
    }

    /// <summary>
    /// Adds <paramref name="hostName"/> to what <paramref name="session"/> alone allows or denies (its egress-grants),
    /// and applies the config files with it as <see cref="Update"/> does.
    /// </summary>
    /// <param name="session">The running session.</param>
    /// <param name="hostName">The host, as the proxy's ask named it: the agent chose it, so it must be one exact host
    /// name (<see cref="EgressGrants.IsGrantable"/>), or nothing is written.</param>
    /// <param name="kind">Whether the session allows or denies it.</param>
    /// <returns>Whether its proxy applied the policy with it, or why not.</returns>
    /// <remarks>The grant is written under the session's acl.lock, only once the policy with it has been resolved, so
    /// a broken config file leaves the grants as they were.</remarks>
    public AclUpdateResult Grant(SessionDir session, string hostName, GrantKind kind)
    {
        if (!EgressGrants.IsGrantable(hostName))
            return new AclUpdateResult.Failed($"{Out.Field(hostName)} isn't one host's domain name");
        try
        {
            return UpdateFromConfig(session, grants => grants.With(hostName, kind));
        }
        catch (Exception error) when (error is PenException or IOException or UnauthorizedAccessException)
        {
            return new AclUpdateResult.Failed(Out.Describe(error));
        }
    }

    /// <summary>Does <see cref="Update"/>'s work; what fails under it (a file, a config file, docker) throws.</summary>
    /// <param name="session">The running session.</param>
    /// <param name="grant">What to make of the session's grants, which are written first if it changes them; null
    /// to keep them.</param>
    private AclUpdateResult UpdateFromConfig(SessionDir session, Func<EgressGrants, EgressGrants>? grant)
    {
        var env = session.ReadEnv();
        if (!env.TryGetValue("PROJECT_DIR", out var projectDir))
            return new AclUpdateResult.Failed("its session.env is missing");

        using var aclLock = TakeAclLock(session);
        if (aclLock is null)
            return new AclUpdateResult.Failed("another pen allow or pen deny is still applying to it", "try again");
        if (session.ReadProxyConfig() is not { } config)
            return new AclUpdateResult.Failed("its proxy.json is missing or damaged");
        var grants = session.ReadEgressGrants();
        var granted = grant?.Invoke(grants) ?? grants;
        var policy = EgressPolicyResolver.ForRunningSession(host, session, projectDir, catalog, granted);
        if (!ReferenceEquals(granted, grants))
            session.WriteEgressGrants(granted);
        var revision = config.Policy.Revision + 1;
        try
        {
            session.WriteProxyConfig(config with { Policy = ProxyConfigFile.PolicySettings.From(policy, revision) });
        }
        catch (Exception error) when (grant is not null && error is IOException or UnauthorizedAccessException)
        {
            // The grants hold it already, and every later update of the session's policy resolves it from them.
            return new AclUpdateResult.Failed($"its proxy.json couldn't be written: {Out.Describe(error)}",
                "the grant is saved: it applies once pen allow or pen deny next updates the session", Written: true);
        }
        try
        {
            using var control = ProxyControl.ForSession(session, env, clock);
            // With no proxy container yet (the session is starting), the one that starts reads the policy from
            // proxy.json; once the agent's container has stopped (the session is ending, maybe under this call),
            // nothing is left to enforce one. Either way the change is all the session will see. A proxy that has
            // stopped while the agent runs throws: the session has no network until it's started again.
            control.SetPolicyIfRunning(policy, revision);
        }
        catch (Exception error) when (error is PenException or IOException or UnauthorizedAccessException)
        {
            // proxy.json (and the grants) hold the change already: a proxy that starts again starts from it.
            return new AclUpdateResult.Failed(Out.Describe(error), Written: true);
        }
        return new AclUpdateResult.Applied();
    }

    /// <summary>
    /// Takes <paramref name="session"/>'s acl.lock exclusive, waiting while another pen allow or pen deny holds it.
    /// </summary>
    /// <returns>The lock, or null when it's still held after <see cref="AclLockWait"/>.</returns>
    [SuppressMessage("Reliability", "CA2000", Justification = "The lock is returned to the caller, which disposes it")]
    private FileLock? TakeAclLock(SessionDir session)
    {
        var held = FileLock.TryTake(session.AclLockFile, exclusive: true);
        if (held is not null)
            return held;
        Out.WriteLine(
            $"waiting for another pen allow or pen deny applying to the running session {session.ComposeProject}");
        return Retry.Poll(
            () => FileLock.TryTake(session.AclLockFile, exclusive: true), AclLockPoll, AclLockWait, clock);
    }
}

/// <summary>How <see cref="SessionAclUpdater.Update"/> went for one session.</summary>
internal abstract record AclUpdateResult
{
    private AclUpdateResult()
    {
    }

    /// <summary>The session's proxy applied the policy.</summary>
    public sealed record Applied : AclUpdateResult;

    /// <summary>The session wasn't updated, or its proxy didn't apply the policy.</summary>
    /// <param name="Reason">Why, worded for the line naming the session.</param>
    /// <param name="Hint">What to do next, if there's advice.</param>
    /// <param name="Written">Whether the change was written to the session's files before it failed: its proxy.json
    /// (and its egress-grants for a grant), so its proxy applies it once it restarts, or for a grant its egress-grants
    /// alone, so the next update of its policy takes it (<see cref="Hint"/> says which).</param>
    public sealed record Failed(string Reason, string? Hint = null, bool Written = false) : AclUpdateResult;
}
