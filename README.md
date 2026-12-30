<img src="./docs/assets/pen-logo-black.svg#gh-light-mode-only" alt="Pen Logo" width="192"><img src="./docs/assets/pen-logo-white.svg#gh-dark-mode-only" alt="Pen Logo" width="192">

# Pen

[![CI status on main](https://github.com/mmonteleone/pen/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/mmonteleone/pen/actions/workflows/ci.yml)

Pen lets you run coding agents in a container alongside your usual development tools. The agent works on **your live checkout** with permission prompts off. Pen limits outbound traffic and protects Git config and hooks.

Pen gives you the isolation to let an agent work independently without giving up the immediacy of working alongside it in your own development environment.

```sh
cd ~/myproject
pen claude     # or pen codex, pen opencode, pen pi
```

Pen builds the image, installs the agent, and sets up the mounts and proxy. You don't need a Dockerfile or project config.

[Get started](#getting-started) · [Working with Pen](#working-with-pen) · [Everyday commands](#everyday-commands) · [Configuration](#configuration) · [Limitations](#when-to-take-extra-care)

## Why use Pen?

If the container has its own checkout, your host editor and dev server see a different copy of the code. A plain read-write mount gives you live edits, but it also lets the agent rewrite `.git/config` or install a hook. Even a background `git status` from your IDE could then run the agent's code on your machine.

**Pen mounts the working tree directly and puts a proxy in front of `.git` and the network.** Your tools see the same files at the same paths. The agent can branch, commit, and rebase while you use Git on the host (except during [Docker-in-Docker sessions](#when-to-take-extra-care)).

### How it works

<img src="./docs/assets/how-it-works-light.svg#gh-light-mode-only" alt="The agent writes directly to the checkout. The proxy filters Git writes and outbound requests, watches for new repos, and reports its status to Pen on the host."><img src="./docs/assets/how-it-works-dark.svg#gh-dark-mode-only" alt="The agent writes directly to the checkout. The proxy filters Git writes and outbound requests, watches for new repos, and reports its status to Pen on the host.">

**Git.** [The proxy](docs/sessions.md#pens-proxy) filters writes to Git directories and blocks changes to config and hooks. It also watches for new repos and moves them aside, even if you cloned them on the host. Pen pauses the agent if the proxy falls behind and checks the working tree again at exit.

**Network.** A container can normally reach the open internet. Pen's proxy allows outbound HTTP and HTTPS only to domains on the session's allowlist. GitHub, npm, and PyPI are included by default. Pen automatically adds the domains listed for each agent and toolchain you select.

You can [allow or deny domains](docs/network.md) per project or across all projects. If a build needs another registry, run `pen allow` on the host to see what was blocked, then `pen allow <domain>` to grant access. Retry the build without restarting the session. To decide before a request fails, run [`pen watch`](docs/network.md#decide-while-the-agent-waits) in another terminal and answer with one key while the agent waits.

Pen enforces these rules outside the agent. They apply to package installers, tests, and interactive shells too. You can switch between [Claude Code, Codex, OpenCode, and Pi](docs/tools.md#agents) without setting up a different sandbox for each one.

## Working with Pen

Pen runs the agent as your user. Your home directory, SSH agent, and Docker socket stay outside the sandbox. Each repo gets a [separate home](docs/sandbox-home.md) instead, which `pen home` locates on your machine, and you choose which of your own files to copy into it.

Node, Python, Git, and C build tools come with every session. For example, `pen --tool go:1.27 claude` builds an image with Claude Code and the latest Go 1.27 patch release. Pen configures access to Go's module proxy and checksum database automatically and reuses the image across projects with the same tools.

| Task | How Pen helps |
|---|---|
| [Choose a toolchain](docs/tools.md#adding-tools) | Run `pen tools` to see the default versions of Go, .NET, Rust, and Java. Use `--tool` for one session or save versions in [project config](#configuration). |
| [Keep logins and settings](docs/sandbox-home.md) | Log in once per repo, even across rebuilds and worktrees. Give every sandbox copies of the instructions, skills, and dotfiles you already use. |
| [Update network access](docs/network.md) | Block a domain with `pen deny <domain>`, even if a tool added it. Use `--global` to apply the rule across projects. |
| [Hide or replace files](docs/configuration.md#hiding-files-from-the-agent) | Give the agent an `.env` with test values while your host keeps the real file. Check the [filesystem limits](docs/limitations.md#hidden-and-replaced-files). |
| [Protect files host tools run](docs/configuration.md#protecting-files-host-tools-act-on) | Make `.vscode/`, `.mcp.json`, `.envrc`, and similar files read-only in the sandbox, so the agent can't edit what your tools run. Check the [limits](docs/limitations.md#protected-files). |
| [Run tests beside the agent](docs/sessions.md#attaching-to-a-running-session) | `pen attach` opens a shell in the running container with the same installed tools and dependencies. |
| [Run agents in parallel](docs/worktrees.md) | Give each task its own checkout and branch. `pen worktree list` shows which checkouts have active sessions. |
| [Preview a dev server](docs/sessions.md#dev-servers) | Forward a port to localhost and open the sandbox's dev server in your browser. |
| [Run Testcontainers or Compose](docs/sessions.md#docker-in-docker) | `--docker` starts a dedicated privileged daemon. [Keep host Git out of the repo](#when-to-take-extra-care) while it runs. |
| [Sign commits](docs/sessions.md#commit-signing) | After review, use `pen sign` to sign the agent's commits without giving it your signing key. |

## Getting started

You'll need macOS or Linux and Docker with Compose v2.

- **macOS** — Pen is tested with OrbStack and Docker Desktop. To build from source, install the [.NET 11 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/11.0) and Xcode command-line tools (`xcode-select --install`).
- **Linux** — Use Linux 5.6 or later with FUSE, glibc 2.34 or later, and rootful or rootless Docker. The installer builds in Docker.

See [platform requirements](docs/sessions.md#platforms) for Docker VMs, rootless Docker, and filesystem support.

### Install from source

> [!NOTE]
> Homebrew packages are coming soon.

```sh
git clone https://github.com/mmonteleone/pen.git
cd pen
cli/install.sh
```

The installer writes `~/.local/bin/pen`. Make sure `~/.local/bin` is on your `PATH`, then run `pen --version`. For prebuilt binaries, see [Releases](https://github.com/mmonteleone/pen/releases). You can also turn on [Tab completion](docs/reference.md#shell-completion) for bash, zsh, or fish.

### Start a session

**Save your work and check for secrets first.** The agent can delete files and unpushed commits or upload anything it reads to an allowed destination.

From your project root, choose an agent. The first run can take a few minutes while Pen builds the image. Later sessions reuse it.

```sh
cd ~/myproject
pen claude     # or pen codex, pen opencode, pen pi
```

Log in inside the sandbox when prompted. For Codex, you can run `pen codex login --device-auth` first. For private repos, use a [scoped GitHub token](docs/configuration.md#github). The agent gets all the permissions you grant it.

Ask the agent to run the test suite and explain any failures. To investigate alongside it, open a second terminal in the same checkout.

```sh
pen ps         # see what's running
pen attach     # open a shell in the agent's container
```

If a download fails, [check for blocked hosts](docs/network.md#allow-a-blocked-request) from the project directory on the host. Type `exit` to leave an attached shell first.

Exit the agent and any attached shells, then read Pen's warnings. Review the changes before running project code on the host.

## Everyday commands

```sh
# Start a session
pen --tool go claude      # with an extra toolchain
pen --port 5173 claude    # with a dev server port forwarded
pen                       # a shell instead of an agent
pen run npm ci            # one command, then exit

# While it runs, from another terminal in the same directory
pen allow                 # see what the proxy blocked
pen allow example.com     # let a domain through
pen watch                 # approve blocked requests as they happen

# Give a second agent its own checkout
pen worktree add ../myproject-feature -b feature
cd ../myproject-feature
pen codex

# After reviewing commits and ending all sessions in the repo
pen sign                  # sign the agent's commits before pushing
```

Put Pen's options before the agent name. Everything after the name goes to the agent, so `pen claude --help` shows Claude's help.

See [all commands](docs/reference.md#commands) for worktree listing and removal, deny rules, project approvals, upgrades, and cleanup.

## Configuration

Run `pen init` to generate a commented `.pen/config.toml` with suggested tools, file-hiding rules, and protected paths. Review the result before committing it. For example, a Go project with a Vite front end might use these settings.

```toml
tools = ["go"]                # Node and Python are already installed
ports = [5173, 8080]          # forward to localhost on the host
allow = ["api.stripe.com"]
deny = ["gist.github.com"]    # overrides allow rules
hide = [".env", "secrets/", "**/*.pem"]
replace = { ".env" = ".pen/agent.env" }  # or even provide the agent its own .env
protect = [".vscode/", ".envrc"]  # read-only for the agent
```

Pen asks before using [project settings that expand access](docs/configuration.md#approving-project-settings), including new tools and allowed domains. Keep personal tokens and defaults in `~/.config/pen/config.toml`. That's also where you list the instructions, skills, and dotfiles to [copy into every sandbox](docs/sandbox-home.md#where-its-files-come-from). For every file and directory Pen uses, see [where everything lives](docs/configuration.md#where-everything-lives).

## When to take extra care

- **Host tools can run edited files.** Review scripts, editor tasks, and hooks in the working tree, including ignored files. Use [`protect`](docs/configuration.md#protecting-files-host-tools-act-on) for the ones the agent has no need to change. A dev server with hot reload can execute changes immediately. Avoid running Git in newly created repos while the watcher catches up.
- **Docker-in-Docker can bypass Git protections, file hiding, and protected paths.** Keep host Git, IDE Git integrations, and Git-aware prompts out of the repo and all its worktrees until the last `--docker` session ends. Read Pen's warnings before using Git again.
- **Hidden files can still be in Git history.** On [case-insensitive filesystems](docs/limitations.md#hidden-and-replaced-files), another spelling of a filename can also expose the original.

See [limitations](docs/limitations.md) for the remaining risks, including shared caches and agent-written settings.

## Documentation

**Using Pen**

- [Sessions](docs/sessions.md)
- [Worktrees](docs/worktrees.md)
- [Running Pen in herdr](docs/herdr.md)
- [Command reference](docs/reference.md)

**Setup**

- [Configuration](docs/configuration.md)
- [Tools and agents](docs/tools.md)
- [Sandbox home](docs/sandbox-home.md)
- [Network](docs/network.md)

**Safety and recovery**

- [Limitations](docs/limitations.md)
- [Troubleshooting](docs/troubleshooting.md)
- [Git precautions and recovery](docs/git-safety.md)

[Contributing](CONTRIBUTING.md) · [Report a vulnerability](SECURITY.md) · [MIT License](LICENSE) · [Code of conduct](CODE_OF_CONDUCT.md)
