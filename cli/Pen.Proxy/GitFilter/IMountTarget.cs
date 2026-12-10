namespace Pen.Proxy.GitFilter;

/// <summary>The process start.sh mounted the git filter's exports for: the init of the agent's container (or dind's),
/// in the PID namespace pen-proxy shares with it.</summary>
internal interface IMountTarget
{
    /// <summary>Tells whether the target has ended or is ending, which takes its mount namespace and every mount in
    /// it, the filter's included.</summary>
    /// <remarks>Only for what the target's process shows plainly: a target this can't tell about is taken to live
    /// on, since pen-proxy then fails and Docker brings it back to mount again, which is harmless where the target
    /// is gone, while taking a live one for gone would leave it without the filter.</remarks>
    public bool IsGone();
}
