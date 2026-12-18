namespace Pen.Proxy.Egress;

/// <summary>One request held on an ask (<see cref="EgressAsks.TryHold"/>), waiting for the ruling it goes on with.
/// </summary>
internal sealed class EgressHold
{
    private readonly EgressAsks _asks;

    // Completed once, with the ruling the request goes on with; continuations never run under the asks' lock.
    private readonly TaskCompletionSource<EgressRuling> _decided =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Holds a request on <paramref name="ask"/>.</summary>
    /// <param name="asks">The asks it's held among.</param>
    /// <param name="ask">The ask it waits on.</param>
    public EgressHold(EgressAsks asks, EgressAsk ask)
    {
        _asks = asks;
        Ask = ask;
    }

    /// <summary>Gets the ask it waits on.</summary>
    public EgressAsk Ask { get; }

    /// <summary>Gets whether it's decided.</summary>
    public bool IsDecided => _decided.Task.IsCompleted;

    /// <summary>Waits until something decides the request.</summary>
    /// <param name="leaveToken">Cancelled when the request stops waiting, as when its client closes: it's refused,
    /// and the ask goes on for the others.</param>
    /// <param name="stoppingToken">Cancelled when the server stops: the ask ends, refusing all it holds.</param>
    /// <returns>The ruling to go on with: an allowance from a policy or a "once" answer, or a refusal.</returns>
    public async Task<EgressRuling> WaitAsync(CancellationToken leaveToken, CancellationToken stoppingToken)
    {
        // A token already cancelled runs its callback here, at once.
        using (stoppingToken.UnsafeRegister(static state => (state as EgressHold)?.Stop(), this))
        using (leaveToken.UnsafeRegister(static state => (state as EgressHold)?.Leave(), this))
            return await _decided.Task;
    }

    /// <summary>Decides the request, if nothing has yet.</summary>
    /// <param name="ruling">The ruling it goes on with.</param>
    public void Decide(EgressRuling ruling) => _decided.TrySetResult(ruling);

    private void Stop() => _asks.Stop(Ask);

    private void Leave() => _asks.Leave(this);
}
