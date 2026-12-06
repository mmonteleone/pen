<img src="./docs/assets/pen-logo-black.svg#gh-light-mode-only" alt="Pen Logo" width="192"><img src="./docs/assets/pen-logo-white.svg#gh-dark-mode-only" alt="Pen Logo" width="192">

# Pen

[![CI status on main](https://github.com/mmonteleone/pen/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/mmonteleone/pen/actions/workflows/ci.yml)

Run coding agents in a container that can reach only your project, the tools they need and the network destinations you allow. Agents run with permission prompts off, so they can install dependencies, run tests and commit without asking you about each command. Your SSH keys, other host files and the project secrets you choose to hide stay out of reach.

```sh
cd ~/myproject
pen claude
```

Pen builds the image, installs the agent, and runs the container and egress proxy. You don't need a Dockerfile or project config to start, and your host setup stays as it is. The one habit to change: the agent edits your live checkout, including `.git`, so keep host Git out of the repo until every session ends. When a session ends, Pen checks the repo and tells you what it found.

## What you get

- **A containerized agent on your live checkout.** Run [Claude Code, Codex, OpenCode or Pi](docs/tools.md#agents) with your project mounted read-write. Your editor, dev server and tests on the host see changes as they happen.
- **Control over outbound traffic.** Common developer services are allowed by default. See what was blocked and allow or deny domains while the agent works.
- **Control over project secrets.** [Hide files or directories, or substitute safe copies](docs/configuration.md#hiding-files-from-the-agent): the agent can see an empty `.env`, or one with placeholder values, while your host keeps the real file.
- **Development tools.** Node, Python, Git and C build tools are included. Add .NET, Go, Rust or Java with `--tool`. Pen reuses built images across projects. Forward dev server ports or enable Docker-in-Docker when needed.
- **Git without your host keys.** Agents can commit, branch and rebase. Give them a scoped GitHub token for private repos and `gh`, then sign and push from the host afterwards.
- **More shells beside the agent.** [`pen attach`](docs/sessions.md#attaching-to-a-running-session) opens a shell or runs a command in a running session, with the same files, network and Docker daemon.
- **Parallel work in separate checkouts.** [Create, list and remove worktrees](docs/worktrees.md) while agents run. Matching project approvals carry over, and each worktree has its own Docker-in-Docker data.
- **Persistent logins and settings.** Logins, settings and caches stay with the repo through container and image rebuilds, and are shared across its worktrees. `pen home` shows where they live on the host. Keep shared agent instructions, MCP settings and shell config in one [home seed](docs/home-seed.md).
- **Optional project defaults.** Commit tools, network rules and file-hiding settings in `.pen/config.toml` to share the setup. Pen asks before using project settings that expand access.

## How it works

```text
host
├── pen                   builds images, starts each session, checks the repo when it ends
└── Docker, per session
    ├── agent container   your project at the same path (read-write), with .git config
    │                     and hooks read-only, and the repo's sandbox home as ~
    ├── proxy             Squid: the agent's only route out, filtered by domain name
    └── dind              optional (--docker): a Docker daemon for the agent
```

The agent container sits on an internal Docker network whose only way out is the proxy. It runs as your user ID, so files it creates in the project are yours. It gets no host home directory, SSH agent or host Docker socket: only the project, its own sandbox home, a shared package cache, and the tokens and environment variables you configure. Each session gets its own containers, while images are built once and shared.

## Know the tradeoffs

Pen limits what an agent can reach. It doesn't stop the agent from damaging what it can reach, and it isn't a VM.

- **The project is writable.** An agent can delete files, uncommitted work and unpushed commits. Keep backups and push what matters.
- **`.git` is untrusted during a session.** An agent can plant config that makes host Git run its code. Keep host Git, IDE Git integrations and Git-aware shell prompts out of the repo until every session ends, then read Pen's warnings.
- **Allowed domains can receive uploads.** The allowlist limits where traffic goes, not what's sent. Tokens you give the agent keep their usual permissions.
- **Docker-in-Docker weakens the sandbox.** `--docker` gives the agent a privileged daemon that can undo Git and file-hiding protections.
- **Review agent-written files before host tools run them.** Build scripts, `.envrc`, editor tasks and agent settings in the project can run commands on your host.

[Limitations](docs/limitations.md) covers each of these in detail.

## Getting started

### Requirements

- macOS or Linux
- Docker and Compose v2

On macOS, Pen is tested with [OrbStack](https://orbstack.dev). On Linux, the binary needs glibc 2.34 or later and works with rootful or rootless Docker.

### Install from a package

> [!NOTE]
> Homebrew packages are not yet available, but are coming soon.

_With [Homebrew](https://brew.sh) on macOS or Linux:_

```sh
brew install mmonteleone/tap/pen
```

Alternatively, download a package from [releases](https://github.com/mmonteleone/pen/releases).

### Or build from source

- On macOS, you'll need the [.NET 11.0 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/11.0) and Xcode command-line tools (`xcode-select --install`).
- On Linux, the installer builds in a container, so you don't need an SDK.

```sh
git clone https://github.com/mmonteleone/pen.git
cd pen
cli/install.sh
```

This builds `pen` for your machine and installs it to `~/.local/bin/`, so make sure that's in your `PATH`.

### Start a session

Start an agent from the root of your project or repo:

```sh
cd ~/myproject
pen claude
```

The first session builds the image and installs the agent, which can take a few minutes. Later sessions reuse them. Log in inside the sandbox when prompted. You log in once per repo, and the login survives rebuilds. For Codex, run `pen codex login --device-auth` first.

For private repositories, add a [read-only GitHub token](docs/configuration.md#github) to your user config.

If a download or API call fails, run `pen allow` in another terminal in the same directory to see what was blocked, then `pen allow <domain>` to let it through.

Exit the agent to end the session. Pen prints any blocked domains and Git warnings. Read them, wait for other sessions in the repo and its worktrees to end, then review the changes on the host. Use [`pen sign`](docs/sessions.md#commit-signing) if you want to sign the agent's commits before you push.

## Everyday commands

| Task | Command |
|---|---|
| Start Claude Code | `pen claude` |
| Continue the last conversation | `pen claude --continue` |
| Start another agent | `pen codex`, `pen opencode`, `pen pi` |
| Open a sandbox shell | `pen` |
| Run one command in the sandbox | `pen run npm ci` |
| Open another shell in a running session | `pen attach` |
| See blocked domains | `pen allow` |
| Allow a domain | `pen allow example.com` |
| Forward a dev server port | `pen --port 5173 claude` |
| Add a toolchain for one session | `pen --tool go claude` |
| List sessions across projects | `pen ps` |
| Create a checkout for another task | `pen worktree add ../myproject-feature -b feature` |
| List this repo's checkouts and sessions | `pen worktree list` |
| Remove a finished worktree and its Docker data | `pen worktree remove ../myproject-feature` |
| Find this repo's sandbox home on the host | `pen home` |
| Sign the agent's commits | `pen sign` |

Put Pen's options before the agent name. Everything after the name goes to the agent, so `pen claude --help` shows Claude's help.

`pen allow <domain>` saves the rule to `.pen/config.toml`, creating the file if needed, and applies it to the project's running sessions. Add `--global` to save it in your user config for every project.

See [all commands](docs/reference.md#commands) for deny rules, project approvals, upgrades and cleanup.

## Configuration

Use `.pen/config.toml` to save a project's toolchains, network rules, forwarded ports and [other settings](docs/configuration.md) for later sessions:

```toml
tools = ["go"]
ports = [5173]
hide = [".env", "secrets/"]
```

`pen init` writes a commented starting file, with tools and hide rules filled in from what it finds in the project. Review it before committing.

Keep personal tokens, shared agent settings and hide rules for every project in [`~/.config/pen/`](docs/configuration.md) instead.

## Documentation

- [Sessions](docs/sessions.md): running agents, attaching, the Git workflow, ports and Docker-in-Docker.
- [Network](docs/network.md): allowing and denying domains, and open egress.
- [Configuration](docs/configuration.md): logins, GitHub tokens, agent settings, project settings and hiding files.
- [Reference](docs/reference.md): commands, options, output, upgrading and cleaning up.
- [Troubleshooting](docs/troubleshooting.md): common problems and their fixes.
- [Limitations](docs/limitations.md): what the sandbox protects and where you still need care.
- [Tools and agents](docs/tools.md): versions, agent settings and toolchain notes.
- [Worktrees](docs/worktrees.md): parallel sessions, shared state and worktree cleanup.
- [Home seed](docs/home-seed.md): shared instructions, MCP settings, skills and shell config.
- [Git precautions and recovery](docs/git-safety.md): checks, quarantine notices and recovery failures.
- [Running in herdr](docs/herdr.md): terminal multiplexer setup and session cleanup.
- [Contributing](CONTRIBUTING.md): building, testing and adding tools.
- [Security](SECURITY.md): reporting vulnerabilities.

[MIT License](LICENSE) · [Code of conduct](CODE_OF_CONDUCT.md)
