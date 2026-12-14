<img src="./docs/assets/pen-logo-black.svg#gh-light-mode-only" alt="Pen Logo" width="192"><img src="./docs/assets/pen-logo-white.svg#gh-dark-mode-only" alt="Pen Logo" width="192">

# Pen

[![CI status on main](https://github.com/mmonteleone/pen/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/mmonteleone/pen/actions/workflows/ci.yml)

Run coding agents in a container that can access only your project, the tools they need, and the network destinations you allow. Agents run with permission prompts off, so they can install dependencies, run tests, and commit autonomously. Your keys and any other in-project secrets you choose to hide stay out of reach.

```sh
cd ~/myproject
pen claude
```

Pen builds the image, installs the agent, and starts the container and its egress and file proxy, with no Dockerfile or project config needed. Your workflow stays the same.

## What you get

- **An agent on your live checkout.** Run [Claude Code, Codex, OpenCode, or Pi](docs/tools.md#agents) on your project, mounted read-write at its usual path. Your editor, dev server, and tests on the host see changes as they happen.
- **Control over outbound traffic.** Common developer services are allowed by default. `pen allow` shows what was blocked, and new rules reach running sessions without a restart.
- **Control over project secrets.** [Hide files or directories, or substitute safe copies](docs/configuration.md#hiding-files-from-the-agent), such as an `.env` with placeholder values. Your host keeps the real files.
- **Git without your host keys.** Agents commit, branch, and rebase, while changes to Git config, hooks, and anything else that could coerce host Git to execute code are refused. Add a scoped GitHub token for private repos and `gh`, then `pen sign` and push from the host.
- **Development tools.** Node, Python, Git, and C build tools are included. Add .NET, Go, Rust, or Java with `--tool`, or anything else with a project `Dockerfile`.
- **Parallel work.** [`pen attach`](docs/sessions.md#attaching-to-a-running-session) opens another shell in a running session. [Worktree commands](docs/worktrees.md) give each task its own checkout, even while agents run.

### Also included

- [Logins that persist](docs/configuration.md#sandbox-home) per repo, through rebuilds and across worktrees
- [One set of agent settings](docs/home-seed.md) (instructions, skills, MCP servers) for every sandbox
- [Shareable project setup](#configuration) in `.pen/config.toml`
- [Deny rules and open egress](docs/network.md) for when the allowlist is too loose or too tight
- [Dev server ports](docs/sessions.md#dev-servers) forwarded to the host's localhost
- [Docker-in-Docker](docs/sessions.md#docker-in-docker) for Testcontainers, Compose, and image builds
- Proxy settings handled for Java, Maven, the Docker client, and GitHub SSH remotes
- Every session at a glance across projects, with `pen ps`
- [Upgrades and cleanup](docs/reference.md#upgrading-and-cleaning-up) with `pen upgrade` and `pen clean --stale`
- One session across a workspace of [cloned repos](docs/sessions.md#repos-cloned-inside-the-project) or [linked worktrees](docs/sessions.md#linked-worktrees-of-repos-outside-the-project), each repo's `.git` guarded
- [Script-friendly output](docs/reference.md#output): data on stdout, messages on stderr, tabs when piped

## How it works

<img src="./docs/assets/how-it-works-light.svg#gh-light-mode-only" alt="Diagram: per session, Docker runs the agent container and Pen's proxy. The agent reads and writes the project's working tree directly, reaches .git through the proxy's git filter, which refuses hazardous writes, and reaches the internet through the proxy's egress, which allows listed domains only. The proxy's watcher moves aside new repos in the working tree, and pen on the host keeps watch over the proxy."><img src="./docs/assets/how-it-works-dark.svg#gh-dark-mode-only" alt="Diagram: per session, Docker runs the agent container and Pen's proxy. The agent reads and writes the project's working tree directly, reaches .git through the proxy's git filter, which refuses hazardous writes, and reaches the internet through the proxy's egress, which allows listed domains only. The proxy's watcher moves aside new repos in the working tree, and pen on the host keeps watch over the proxy.">

The agent container gets no host home directory, SSH agent, or host Docker socket: only the project, its own sandbox home, a shared package cache, and the tokens and environment variables you configure. Each session gets its own containers, plus a Docker daemon of its own with `--docker`, while images are built once and shared.

[Pen's proxy](docs/sessions.md#pens-proxy) stands between the agent and two things it could otherwise misuse: the network and your repo's `.git`. The working tree is mounted directly, so builds and editors run at full speed, but each `.git` reaches the agent through the proxy's git filter. Git works as usual there, while the filter refuses the writes that would make Git on your host run the agent's code, such as config, hooks, or a `rebase --exec`. The proxy's watcher covers the other route, a new repo made elsewhere in the project, and moves it aside within moments.

Those protections hold only while the proxy runs, so Pen keeps watch. It checks the proxy about once a second, pauses the agent whenever the proxy is starting, catching up, or restarting, and ends the session if the proxy keeps stopping. When the session ends, Pen checks the working tree for anything the proxy missed.

### Compared with a plain container

Running an agent with `docker run` or a dev container is a good start. Pen can help:

- **Network.** A container usually gets the open internet. Pen allows only the domains you choose, shows what it blocked, and updates the rules live.
- **Git.** A mounted repo lets the agent rewrite `.git/config` and hooks, or plant a new repo anywhere in the project, and host Git, your IDE, or a Git-aware shell prompt then runs its code with your privileges. In a plain container, the only safe course is to keep host Git away until you've inspected `.git` by hand. Pen's proxy refuses those writes as they happen and moves new repos aside, and Pen pauses the agent whenever the proxy isn't ready, so you can keep using Git on the host while the agent works.
- **Credentials.** Mounting `~/.claude`, `~/.ssh`, or the Docker socket hands the agent your host logins or your host's Docker. Pen gives each repo its own home and, when asked, its own Docker daemon.
- **Paths and ownership.** The project keeps its host path and the agent runs as your user, so paths in build output and lock files match the host, and nothing ends up owned by root.
- **Images.** There's no per-project Dockerfile to maintain. Pen builds images from the agent and tools you name, and shares them across projects.

## Know the tradeoffs

Pen limits what an agent can access. It doesn't stop the agent from damaging what it _can_ touch, and it _isn't_ a VM.

- **The project is writable.** An agent can delete files, uncommitted work, and un-pushed commits. Keep backups and push as needed.
- **Allowed domains can receive uploads.** The allowlist limits where traffic goes, not what's sent. Tokens you give the agent keep their usual permissions.
- **Docker-in-Docker weakens the sandbox.** `--docker` gives the agent a privileged daemon whose containers can get past the Git and file-hiding protections. Keep host Git, IDE Git integrations, and Git-aware shell prompts out of the repo until every `--docker` session ends, then read Pen's warnings.
- **Review agent-written files before host tools run them.** Build scripts, editor tasks, and (of course) agent-written code, can run on your host.

[Limitations](docs/limitations.md) covers each of these in detail.

## Getting started

### Requirements

- macOS or Linux
- Docker with Compose

On macOS, Pen is tested with [OrbStack](https://orbstack.dev) and [Docker Desktop](https://www.docker.com/products/docker-desktop/).

On Linux, Pen is tested with Linux 5.6 and later. The binary needs FUSE, glibc 2.34 or later, and works with rootful or rootless Docker.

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
2. Review the changes on the host.
3. Optionally [`pen sign`](docs/sessions.md#commit-signing) the agent's commits once other sessions in the repo and its worktrees have ended, then push.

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

See [all commands](docs/reference.md#commands) for worktree listing and removal, deny rules, project approvals, upgrades, and cleanup.

## Configuration

Use `.pen/config.toml` to save a project's toolchains, network rules, forwarded ports, and [other settings](docs/configuration.md) for later sessions. For a Go API with a Vite front end:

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

Keep personal tokens, shared agent settings, and hide rules for every project in [`~/.config/pen/`](docs/configuration.md) instead.

## Documentation

Using Pen:

- [Sessions](docs/sessions.md): running agents, attaching, the Git workflow, nested repos, ports, Docker-in-Docker, and Pen's proxy
- [Network](docs/network.md): allowing and denying domains, and open egress
- [Configuration](docs/configuration.md): logins, GitHub tokens, agent settings, project settings, and hiding files
- [Tools and agents](docs/tools.md): versions, agent settings, and toolchain notes
- [Worktrees](docs/worktrees.md): parallel sessions, shared state, and worktree cleanup
- [Home seed](docs/home-seed.md): shared instructions, MCP settings, skills, and shell config
- [Running in herdr](docs/herdr.md): terminal multiplexer setup and session cleanup

Looking something up:

- [Reference](docs/reference.md): commands, options, output, upgrading, and cleaning up
- [Troubleshooting](docs/troubleshooting.md): common problems and their fixes

Safety:

- [Limitations](docs/limitations.md): what the sandbox protects and where you still need care
- [Git precautions and recovery](docs/git-safety.md): checks, quarantine notices, and recovery failures
- [Security](SECURITY.md): reporting vulnerabilities

Working on Pen: [Contributing](CONTRIBUTING.md) covers building, testing, and adding tools.

[MIT License](LICENSE) · [Code of conduct](CODE_OF_CONDUCT.md)
