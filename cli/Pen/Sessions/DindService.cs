using Pen.Projects;

namespace Pen.Sessions;

/// <summary>A docker session's dind service: its container's name and the alias the agent reaches it by.</summary>
/// <remarks>
/// The alias is stable per dir (the main checkout or a linked worktree), whose docker sessions run one at a time, and
/// differs between a repo's dirs. The sandbox home, ~/.docker/config.json included, is shared by the repo's dirs, and
/// the Docker client picks a daemon's proxy by its host (image/docker-proxy.sh), so parallel sessions in different
/// dirs each keep their own proxy, and the file gains no entry per session.
/// </remarks>
internal sealed record DindService(string Container, string Alias)
{
    /// <summary>Gets the agent's DOCKER_HOST, which is also the daemon's key in the proxies of config.json.</summary>
    public string Host => $"tcp://{Alias}:2375";

    /// <summary>Gets the alias of the dind of <paramref name="dir"/>'s docker sessions.</summary>
    public static string GetAlias(string dir) => $"dind-{Project.HashPath(dir)}";
}
