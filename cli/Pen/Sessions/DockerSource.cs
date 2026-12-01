namespace Pen.Sessions;

/// <summary>What gave a session Docker-in-Docker, which its refusals name so the user knows what to change.</summary>
internal enum DockerSource
{
    /// <summary>pen --docker, for this session only.</summary>
    Flag,

    /// <summary>docker = true in .pen/config.toml, for every session.</summary>
    ProjectConfig,
}
