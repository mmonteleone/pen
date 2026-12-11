namespace Pen.Sessions;

/// <summary>
/// What a session's proxy checks (<see cref="ProxyLiveness"/>) hold paused, and the stops they've counted: a docker
/// session has two checks, of its proxy and of its proxy-dind, which pause the same containers, and a container
/// stays paused until neither holds it.
/// </summary>
/// <remarks>Each change and the docker call it makes happen under one lock, so a check never unpauses a container the
/// other has just paused for itself, nor pauses one the other is unpausing. The session's marker that a check holds it
/// paused (<see cref="SessionDir.ProxyPausedMarker"/>) is written before a pause and removed once nothing is held,
/// under the same lock, so one check letting go never removes it while the other pauses.</remarks>
/// <param name="marker">The marker's path, or null for none.</param>
internal sealed class PauseHolds(string? marker = null)
{
    private readonly Lock _gate = new();

    private readonly List<(object Holder, string Container)> _held = [];

    private int _stops;

    private int _remounts;

    /// <summary>Gets whether any check holds any container paused.</summary>
    public bool AnyHeld
    {
        get
        {
            lock (_gate)
                return _held.Count > 0;
        }
    }

    /// <summary>Gets the stops counted so far.</summary>
    public int Stops
    {
        get
        {
            lock (_gate)
                return _stops;
        }
    }

    /// <summary>Holds <paramref name="container"/> paused for <paramref name="holder"/>, pausing it with
    /// <paramref name="pause"/> unless another holder already holds it paused.</summary>
    /// <returns>Null once it's held; otherwise why it couldn't be paused.</returns>
    public string? Hold(object holder, string container, Func<string, string?> pause)
    {
        lock (_gate)
        {
            Mark();
            if (!IsHeldByAnother(holder, container) && pause(container) is { } error)
            {
                ClearMarkIfNone();
                return error;
            }
            if (!_held.Contains((holder, container)))
                _held.Add((holder, container));
            return null;
        }
    }

    /// <summary>Lets go of <paramref name="holder"/>'s hold on <paramref name="container"/>, unpausing it with
    /// <paramref name="unpause"/> when no other holder holds it.</summary>
    /// <returns>Whether the hold is gone: false when the unpause failed, and the hold stays.</returns>
    public bool Release(object holder, string container, Func<string, bool> unpause)
    {
        lock (_gate)
        {
            if (!IsHeldByAnother(holder, container) && !unpause(container))
                return false;
            _held.Remove((holder, container));
            ClearMarkIfNone();
            return true;
        }
    }

    /// <summary>Drops <paramref name="holder"/>'s hold on <paramref name="container"/>, which isn't paused any more.
    /// </summary>
    public void Drop(object holder, string container)
    {
        lock (_gate)
        {
            _held.Remove((holder, container));
            ClearMarkIfNone();
        }
    }

    /// <summary>Tells whether a holder other than <paramref name="holder"/> holds <paramref name="container"/>; the
    /// caller holds the lock.</summary>
    private bool IsHeldByAnother(object holder, string container) =>
        _held.Any(held => held.Container == container && held.Holder != holder);

    /// <summary>Writes the marker, for pen ps and pen attach, before a pause; the caller holds the lock.</summary>
    private void Mark()
    {
        if (marker is null)
            return;
        try
        {
            File.WriteAllBytes(marker, []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Only pen ps's mark and pen attach's wording go without it.
        }
    }

    /// <summary>Removes the marker once nothing is held; the caller holds the lock.</summary>
    private void ClearMarkIfNone()
    {
        if (marker is null || _held.Count > 0)
            return;
        try
        {
            File.Delete(marker);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // As above.
        }
    }

    /// <summary>Counts a stop.</summary>
    /// <returns>The stops counted, this one included.</returns>
    public int CountStop()
    {
        lock (_gate)
            return ++_stops;
    }

    /// <summary>Counts a stop to mount an export again that didn't count as a stop.</summary>
    /// <returns>The remounts counted, this one included.</returns>
    public int CountRemount()
    {
        lock (_gate)
            return ++_remounts;
    }
}
