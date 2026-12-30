# Security

If you find a way around Pen's sandbox, use the [private vulnerability report form](https://github.com/mmonteleone/pen/security/advisories/new). Please don't open a public issue or pull request for it.

## What to include

Tell us what you ran, what you expected Pen to stop, and what happened. A small repo or script that reproduces it helps most. Include your OS, Docker engine and version, and whether Docker is rootful or rootless.

This is a personal project, and replies may take a few days. Until the first release, fixes land on `main`.

## What to report

Report sandbox failures involving either an agent or a project opened with Pen.

- Access to host files outside the project and documented mounts
- Outbound traffic that bypasses the proxy or allowlist
- Code execution through host Git despite Pen's Git protections
- Use of domains, tools, Docker, a Dockerfile, or another owner's token without required approval
- Access to credentials the agent wasn't given, such as another owner's GitHub token or your signing key

Please also report bugs in the host CLI, including unsafe file operations, race conditions, or a mismatch between what an approval prompt shows and what Pen allows.

## Known limits and upstream bugs

The [documented limitations](docs/limitations.md) cover uploads to allowed domains, host Git during a session, file hiding and protected paths on case-insensitive filesystems, agent-written sandbox homes, shared caches, and Docker-in-Docker. Please report anything that makes these risks worse than documented.

Report container escapes caused by Docker, kernel, or runtime bugs upstream. If Pen's settings contribute to the problem, report that here too.

An agent can use the permissions you give it. For example, a write-capable token may let it push. See [GitHub token setup](docs/configuration.md#github) for narrower permissions.
