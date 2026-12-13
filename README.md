<img src="./docs/assets/pen-logo-black.svg#gh-light-mode-only" alt="Pen Logo" width="128"><img src="./docs/assets/pen-logo-white.svg#gh-dark-mode-only" alt="Pen Logo" width="128">

# Pen

[![CI status on main](https://github.com/mmonteleone/pen/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/mmonteleone/pen/actions/workflows/ci.yml)

Run coding agents in a container that can access only your project, the tools they need, and the network destinations you allow. Agents run with permission prompts off, so they can install dependencies, run tests and commit autonomously. Your keys and any other in-project secrets you choose to hide stay out of reach.

```sh
cd ~/myproject
pen claude
```

Pen builds the image, installs the agent, and starts the container and its egress proxy, with no Dockerfile or project config needed. Your host workflow stays the same: the agent edits your live checkout, `.git` included, through a proxy that refuses the writes that would make host Git run its code, so host Git and your IDE keep working beside it. The exception is a session with its own Docker daemon (`--docker`): keep host Git out of the repo until it ends and Pen has checked it.

## What you get

- **An agent on your live checkout.** Run [Claude Code, Codex, OpenCode or Pi](docs/tools.md#agents) on your project, mounted read-write at its usual path. Your editor, dev server and tests on the host see changes as they happen.
- **Control over outbound traffic.** Common developer services are allowed by default. `pen allow` shows what was blocked, and new rules reach running sessions without a restart.
- **Control over project secrets.** [Hide files or directories, or substitute safe copies](docs/configuration.md#hiding-files-from-the-agent), such as an `.env` with placeholder values. Your host keeps the real files.
- **Git without your host keys.** Agents commit, branch and rebase with Git config and hooks read-only, and Pen refuses their writes that would make host Git run code as they're made. Add a scoped GitHub token for private repos and `gh`, then sign and push from the host.
- **Development tools.** Node, Python, Git and C build tools are included. Add .NET, Go, Rust or Java with `--tool`, or anything else with a project `Dockerfile`.
- **Parallel work.** [`pen attach`](docs/sessions.md#attaching-to-a-running-session) opens another shell in a running session. [Worktree commands](docs/worktrees.md) give each task its own checkout, even while agents run.

### Also included

- [Logins that persist](docs/configuration.md#sandbox-home) per repo, through rebuilds and across worktrees
- [One set of agent settings](docs/home-seed.md) (instructions, skills, MCP servers) for every sandbox
- [Shareable project setup](#configuration) in `.pen/config.toml`
- [Deny rules and open egress](docs/network.md) for when the allowlist is too loose or too tight
- [Dev server ports](docs/sessions.md#dev-servers) forwarded to the host's localhost
- [Docker-in-Docker](docs/sessions.md#docker-in-docker) for Testcontainers, Compose and image builds
- Proxy settings handled for Java, Maven, the Docker client and GitHub SSH remotes
- Every session at a glance across projects, with `pen ps`
- [Upgrades and cleanup](docs/reference.md#upgrading-and-cleaning-up) with `pen upgrade` and `pen clean --stale`
- [Script-friendly output](docs/reference.md#output): data on stdout, messages on stderr, tabs when piped

## How it works

```text
host
├── pen                   builds images, starts each session, pauses the agent while
│                         its proxy isn't ready, and at the end moves aside repos the agent left
└── Docker, per session
    ├── agent container   your project at the same path (read-write), with .git served
    │                     by the proxy, and the repo's sandbox home as ~
    ├── proxy             Pen's proxy: the agent's only route out, filtered by domain
    │                     name, and the git filter and watcher for the project's repos
    └── dind              optional (--docker): a Docker daemon for the agent, with a
                          proxy-dind serving it the repos
```

The agent container sits on an internal Docker network whose only way out is the proxy. It gets no host home directory, SSH agent or host Docker socket: only the project, its own sandbox home, a shared package cache, and the tokens and environment variables you configure. Each session gets its own containers, while images are built once and shared. [Pen's proxy](docs/sessions.md#pens-proxy) comes from a small image that each release of Pen pins by digest, and runs `pen-proxy` without the privileges it mounts the git filter with.

### Compared with a plain container

Running an agent with `docker run` or a dev container is a good start. Pen can help:

- **Network.** A container usually gets the open internet. Pen allows only the domains you choose, shows what it blocked, and updates the rules live.
- **Git.** A mounted repo lets the agent rewrite `.git/config` and hooks, which host Git then runs. Pen serves `.git` through a proxy that keeps them read-only and refuses the rest of what would make host Git run the agent's code, as it's written, and moves aside a repo the agent makes elsewhere in the project. Git that writes thousands of objects at once is slower for it.
- **Credentials.** Mounting `~/.claude`, `~/.ssh` or the Docker socket hands the agent your host logins or your host's Docker. Pen gives each repo its own home and, when asked, its own Docker daemon.
- **Paths and ownership.** The project keeps its host path and the agent runs as your user, so paths in build output and lock files match the host, and nothing ends up owned by root.
- **Images.** There's no per-project Dockerfile to maintain. Pen builds images from the agent and tools you name, and shares them across projects.

## Know the tradeoffs

Pen limits what an agent can access. It doesn't stop the agent from damaging what it _can_ touch, and it _isn't_ a VM.

- **The project is writable.** An agent can delete files, uncommitted work and un-pushed commits. Keep backups and push as needed.
- **`.git` changes under you during a session.** Pen's proxy refuses the agent's writes that would make host Git run its code and moves aside a repo the agent makes, within moments and again when the session ends, so host Git run in the moment before could still use one. Review the agent's commits before you sign or push. With `--docker`, keep host Git, IDE Git integrations and Git-aware shell prompts out of the repo until every `--docker` session ends, then read Pen's warnings.
- **Allowed domains can receive uploads.** The allowlist limits where traffic goes, not what's sent. Tokens you give the agent keep their usual permissions.
- **Docker-in-Docker weakens the sandbox.** `--docker` gives the agent a privileged daemon that can undo Git and file-hiding protections.
- **Review agent-written files before host tools run them.** Build scripts, editor tasks, and (of course) agent-written code, can run on your host.

[Limitations](docs/limitations.md) covers each of these in detail.

## Getting started

### Requirements

- macOS or Linux
- Docker and Compose v2

On macOS, Pen is tested with [OrbStack](https://orbstack.dev). Its integration suite has also been run on Docker Desktop for Mac. On both, a rename on the host above a repo a session serves [can briefly expose its git dir](docs/limitations.md#git-during-and-after-a-session) to the agent. On Linux, the binary needs glibc 2.34 or later and works with rootful Docker, or rootless Docker with cgroup v2. Docker needs Linux 5.6 or later with FUSE, in its VM on macOS: see [platforms](docs/sessions.md#platforms).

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

The first session builds the image and installs the agent, which can take a few minutes. Later sessions reuse them. Log in inside the sandbox when prompted. You log in once per repo, and the login survives rebuilds.

For private repositories, add a [read-only GitHub token](docs/configuration.md#github) to your user config.

If a download or API call fails, run `pen allow` in another terminal in the same directory to see what was blocked, then `pen allow <domain>` to let it through. The rule is saved in `.pen/config.toml` for later sessions.

When you're done, exit the agent. Then:

1. Read Pen's warnings about blocked domains and Git.
2. Wait for any other sessions in the repo and its worktrees to end.
3. Review the changes on the host, optionally [`pen sign`](docs/sessions.md#commit-signing) the agent's commits, and push.

## Everyday commands

```sh
# Start a session
pen claude                # Claude Code; also codex, opencode or pi
pen --tool go claude      # with an extra toolchain
pen --port 5173 claude    # with a dev server port forwarded
pen                       # a shell instead of an agent
pen run npm ci            # one command, then exit

# While it runs, from another terminal in the same directory
pen allow                 # see what the proxy blocked
pen allow example.com     # let a domain through
pen attach                # open another shell in the session
pen ps                    # list sessions across projects

# Work on another task in parallel
pen worktree add ../myproject-feature -b feature

# After the session
pen sign                  # sign the agent's commits before pushing
```

Put Pen's options before the agent name. Everything after the name goes to the agent, so `pen claude --help` shows Claude's help.

See [all commands](docs/reference.md#commands) for worktree listing and removal, deny rules, project approvals, upgrades and cleanup.

## Configuration

Use `.pen/config.toml` to save a project's toolchains, network rules, forwarded ports and [other settings](docs/configuration.md) for later sessions. For a Go API with a Vite front end:

```toml
tools = ["go"]                # Node and Python come with every session

# Domains beyond Pen's defaults and the ones tools add
allow = [
  "api.stripe.com",           # integration tests use Stripe's test mode
  ".sentry.io",               # a leading dot includes subdomains
]
deny = ["gist.github.com"]    # deny wins over every allow

ports = [5173, 8080]          # Vite and the API, at localhost on the host

hide = [
  ".env",                     # every .env, at any depth
  "secrets/",
  "**/*.pem",
]
replace = { ".env" = ".pen/agent.env" }   # the root .env shows placeholder values instead
```

`pen init` writes a commented starting file, with tools and hide rules filled in from what it finds in the project. Review it before committing. Pen asks you to approve new domains and tools from `.pen/` before a session uses them, since a clone or an agent could have written them.

Keep personal tokens, shared agent settings and hide rules for every project in [`~/.config/pen/`](docs/configuration.md) instead.

## Documentation

Using Pen:

- [Sessions](docs/sessions.md): running agents, attaching, the Git workflow, ports, Docker-in-Docker and Pen's proxy
- [Network](docs/network.md): allowing and denying domains, and open egress
- [Configuration](docs/configuration.md): logins, GitHub tokens, agent settings, project settings and hiding files
- [Tools and agents](docs/tools.md): versions, agent settings and toolchain notes
- [Worktrees](docs/worktrees.md): parallel sessions, shared state and worktree cleanup
- [Home seed](docs/home-seed.md): shared instructions, MCP settings, skills and shell config
- [Running in herdr](docs/herdr.md): terminal multiplexer setup and session cleanup

Looking something up:

- [Reference](docs/reference.md): commands, options, output, upgrading and cleaning up
- [Troubleshooting](docs/troubleshooting.md): common problems and their fixes

Safety:

- [Limitations](docs/limitations.md): what the sandbox protects and where you still need care
- [Git precautions and recovery](docs/git-safety.md): checks, quarantine notices and recovery failures
- [Security](SECURITY.md): reporting vulnerabilities

Working on Pen: [Contributing](CONTRIBUTING.md) covers building, testing and adding tools.

[MIT License](LICENSE) · [Code of conduct](CODE_OF_CONDUCT.md)
