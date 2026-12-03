# Using Pen

This guide covers day-to-day use. See the [README](../README.md#getting-started) to install Pen and the [limitations](limitations.md) for what the sandbox protects.

 - [Running a session](#running-a-session)
   - [attaching](#attaching-to-a-running-session)
 - [Git in the sandbox](#git-in-the-sandbox)
   - [signing](#commit-signing)
   - [worktrees](worktrees.md)
   - [submodules](#submodules)
 - [Network](#network)
 - [Configuration](#configuration)
   - [logins](#logins-and-api-keys)
   - [GitHub](#github)
   - [agent settings](#agent-config-the-home-seed)
   - [sandbox home](#sandbox-home)
   - [project settings](#project-settings)
   - [file hiding](#hiding-files-from-the-agent)
 - [Tools](#tools)
 - [Dev servers](#dev-servers)
 - [Docker-in-Docker](#docker-in-docker)
 - [Upgrading and cleaning up](#upgrading-and-cleaning-up)
 - [Commands](#commands)
 - [Differences from running on the host](#differences-from-running-on-the-host)

## Running a session

Run Pen from your project root. No `.pen/` config or Dockerfile is required:

```sh
pen claude                  # or: pen codex, pen opencode, pen pi
pen                         # interactive shell
pen run npm ci              # run one command
pen attach                  # open another shell in this directory's running session
pen ps                      # list sessions across projects (from the host)
```

Pen mounts the current directory at the same path inside the sandbox. It also works in a plain directory with no Git repo. The first session builds the sandbox image and installs the agent you named. Log in inside the sandbox when prompted. Your logins, settings and caches persist across sessions and linked worktrees of the same repo.

A plain `pen` opens bash, zsh or fish to match your host's `$SHELL`, falling back to bash.

Each `pen` starts a new sandbox. To work beside a running agent in its sandbox, with the same files, network and Docker daemon, use [`pen attach`](#attaching-to-a-running-session) from another terminal.

**Project files are live and agents run with permission prompts off.** Keep host Git, IDE Git integrations and Git-aware prompts out of the checkout and all its worktrees until every session ends. See [what Pen protects](limitations.md#while-a-session-runs).

Ctrl-C goes to the program inside the sandbox. When the program exits, Pen ends the session and reports blocked domains and Git warnings. Warnings start with `pen: warning:`, with any paths and commands indented below. Read them before you review files or commits on the host.

### Options and arguments

- Put Pen's options before the program name. Pen passes everything after that name to the program, so `pen --tool go claude --help` shows Claude's help.
- Use `pen run` when a program shares a name with a Pen subcommand, such as `pen run clean`. Options can follow `run`, as in `pen run --docker claude`.
- Use `pen run --` before a program name that begins with a dash.

## Attaching to a running session

`pen attach` runs a shell, or one command, in a session that's already running: in its agent's container, as the agent's user.

```sh
pen attach                      # a shell in the session running in this directory
pen attach npm test             # one command; its exit code is pen attach's
pen attach --session <id> …     # a session by its pen ps ID, from any directory
```

Put `--session` before the command. Everything from the command's name on goes to the command unchanged. Use `pen attach --` before a command whose name begins with a dash. Without a command, the shell matches your host's `$SHELL`, as with a plain `pen`.

### Which session

Without `--session`, `pen attach` picks the running session whose project directory is the current directory or one it's in, so a subdirectory of the project works too. Pen refuses rather than guess:

- **None running here.** Run `pen ps` for the IDs, then `pen attach --session <id>` from anywhere.
- **Several running here.** Pen lists each one's ID, age and command. Pick one with `--session`.
- **The session is starting or ending.** Try again in a moment. An attach made just as the agent starts waits up to 30 seconds for it.
- **Its agent has exited.** The session is ending, so nothing new can attach, even while other attached shells keep it up.
- **Its Pen has exited** (it was killed). Run `pen true` in the project once no shells are attached, to end it.
- **It was started by an older Pen.** Restart the session to attach to it.

### What the attached command gets

- **Working directory:** the current directory when it's inside the session's project directory, otherwise the project directory.
- **Env:** the env the session's container started with, including proxy settings and the session's `GH_TOKEN` as it was approved at the start (`pen attach` passes no token of its own), plus `COLORTERM` from your terminal. The `[env]` in `~/.config/pen/config.toml` is read again and applied on top, so variables added or changed since the session started take effect. A variable removed from `[env]` since then keeps its start-time value. If that config can't be read, Pen warns and attaches without it, leaving the session's start-time values.
- **Everything else** the agent has: the project mount, `/tmp`, the sandbox home, the allowlist and, in a `--docker` session, its Docker daemon.

### How the session ends

A session runs until its agent and every attached command have exited.

- **The agent exits first.** The session's terminal shows how many attached shells are still running and waits for them. New attaches are refused. The session ends, with the usual Git check, once the last one exits. Press Ctrl-C in the session's terminal to end it at once. A background job left behind by an attached shell doesn't hold the session.
- **A hangup or SIGTERM to the session's own Pen** (closing its terminal, or its pane, though [herdr](herdr.md#exit-the-agent-before-closing-its-pane) then kills it, as in the next case) stops only the agent while shells are attached. They keep running, and the session's Pen ends the session after them, with the usual Git check. Its warnings go to that terminal, so if you closed it you won't see them, including **"git wasn't checked: don't run git here"**. Pen finishes the check a moment after the last attached shell exits, not as it exits. Wait until `pen ps` no longer lists the session, then run `pen true` in the project to finish any cleanup left over, and look for `….pen-quarantine` files in the project and the Git directory before any host Git. A second hangup or SIGTERM removes the container and ends everything. An agent that ignores the stop keeps the session's Pen waiting after the attached shells exit, until a second hangup or SIGTERM.
- **The session's Pen is killed outright.** The container keeps running while shells are attached, and the session still [counts as running](limitations.md#while-a-session-runs). When the last `pen attach` exits, it ends the session the way `pen true` would, stopping the agent if it's still running, with the Git check and its warnings in that terminal. If that `pen attach` is killed too, or its pane closed, nothing ends the session until the next Pen command in the project, and `pen ps` no longer lists it. Run `pen true` there before any host Git.

If the session ends under an attached command, `pen attach` reports that the session ended and exits non-zero.

`pen worktree add` and `pen worktree remove` pause the repo's sessions, attached commands included. A `pen attach` started meanwhile waits for them to resume before its command starts.

### Signals

On a terminal, Ctrl-C and Ctrl-\ go through it to the attached command. A hangup, SIGTERM, SIGINT or SIGQUIT sent to `pen attach` itself is passed on to the command. A signal before `pen attach` starts the command stops it without running the command. One that arrives while the command is starting waits for it, up to 45 seconds, with a note saying so if it has to wait.

When the signal also reaches Docker's exec client (sent to the process group or the terminal, as with Ctrl-C without a terminal or a closed pane), the client stops relaying the command's output without waiting for it. Once `pen attach` has had a signal, it can't tell that exit from the command's own, so an exit of 0, of 128 plus the number of a signal it got, or of 2 after SIGQUIT makes it exit with 128 plus the first signal's number and warn that the command may still be running in the session. Otherwise it exits with the command's own status. After a hangup or SIGTERM, Pen gives the command 5 seconds to exit before it stops the exec.

If `pen attach` is killed outright (SIGKILL), whatever it started may keep running until the session ends. While it runs, a session whose agent has exited keeps waiting for it, as long as the session's own Pen runs. If that Pen is gone too, nothing ends the session until the next Pen command in the project, and `pen ps` doesn't list it meanwhile, so run `pen true` there before any host Git.

## Git in the sandbox

Agents can fetch, commit, branch, merge and rebase. Pen mounts Git config and hooks read-only, so set up remotes, hooks and submodules on the host between sessions. That includes commands such as `git remote add` and hook installers. Use [`pen worktree add` and `pen worktree remove`](#worktrees) to manage checkouts while sessions run.

When all sessions in the repo have ended:

1. Read Pen's warnings.
2. Review the changes and commits on the host.
3. Optionally run [`pen sign`](#commit-signing).
4. Push from the host.

If Pen was killed, run `pen true` from that checkout to finish recovery before using host Git. If Pen reports a cleanup or check failure, follow its recovery advice. See [session-end checks and recovery](git-safety.md#at-session-end).

### Commit signing

After all sessions end, sign the agent's unpushed commits with your host signing key:

```sh
pen sign
git push
```

`pen sign` signs commits since the current branch's upstream, or since `origin/HEAD` if there's no upstream. Use `pen sign <base>` to choose the base. Pen keeps trees, authors and messages, but recreated commits get new hashes. It refuses to rewrite commits already on a remote branch, or to run from a detached HEAD.

For SSH signing, set `gpg.ssh.allowedSignersFile` in your global Git config to a file outside the repo, using an absolute path or `~/…`. Pen verifies the signatures it creates with your global Git settings. If it can't verify them, it may sign those commits again on the next run.

### Worktrees

Use a separate checkout for each parallel task. Pen can create and remove linked worktrees while agents run, pausing the repo's sessions for its Git calls:

```sh
pen worktree add ../myrepo-feature -b feature
cd ../myrepo-feature
pen claude
# after exiting this worktree's agent and saving any work you need:
cd ../myrepo
pen worktree remove ../myrepo-feature
```

Run `pen worktree list` to see each checkout's branch and whether a session runs there. Worktrees share Git data, agent logins and home caches. Each has its own project settings and Docker-in-Docker data, with matching project approvals carried over automatically.

Put worktrees beside the repo. Removing a worktree deletes its checkout, including ignored files, along with its Docker data and approvals. The branch stays. Pen refuses removal while a session runs in that worktree. For other host Git commands, wait for every session in the repo to end.

See [Worktrees](worktrees.md) for command options, what is shared, checkout differences and recovery.

### Submodules

Initialize submodules on the host with `git submodule update --init --recursive` before starting Pen. Agents can work and commit inside an initialized submodule. If Pen refuses a submodule with its own `.git` directory, run `git submodule absorbgitdirs` on the host. Pen supplies only the selected GitHub owner's token, so private submodules under another owner need their own access.

## Network

Outbound HTTP and HTTPS traffic goes through a proxy that allows only listed domains. Other outbound protocols are blocked. The defaults cover common developer services including GitHub, npm and PyPI. Agents and tools add the domains they need when selected.

If a download or API call fails, run these commands on the host from the same project directory:

```sh
pen allow                       # show recently blocked domains
pen allow example.com           # allow one hostname
pen allow .example.com          # include subdomains
pen allow example.com --global  # allow it in every project
pen allow --defaults            # list Pen's built-in domains
```

`pen allow`, `pen deny` and `pen tools` print their listings on stdout, and notes, hints and warnings on stderr (see [Output](#output)). After the blocked domains, `pen allow` prints a hint on stderr with the command that allows them.

Then retry the request in the agent. Pen saves the rule and updates running sessions in the same directory. With `--global`, it saves the rule in your user config and updates sessions across projects. If a live update fails, repeat the command even if the rule was already saved. To remove a rule, edit the config file that contains it and restart the affected sessions.

Allowed destinations can receive uploads. See [network and credential limits](limitations.md#network-and-credentials).

### Denying domains

```sh
pen deny gist.github.com
pen deny                        # list denied domains and where they came from
```

Deny takes precedence over defaults, tool domains and your own allow rules. An exact deny such as `gist.github.com` blocks that host even when `.github.com` is allowed. Use a leading dot to include subdomains, or `--global` to apply the rule across projects. Like `pen allow`, `pen deny` saves the rule and updates running sessions.

Rules match the hostname requested through the proxy, not what's sent over the connection. See [matching by name](limitations.md#matching-by-name).

### Open egress

If the project needs arbitrary domains, allow all of them with a quoted star. Add `--global` to open egress across projects.

```sh
pen allow '*'
```

Open egress still blocks:

- raw IP addresses and names that fail to resolve
- private destinations reached through the wildcard
- anything in `deny`

A domain allowed by name can still resolve to a private address. A project asking for `*` needs approval unless your user config already allows `*`. Pen warns at startup and shows `open` under EGRESS in `pen ps`. [Read the limits of open egress](limitations.md#open-egress).

## Configuration

| Location | What goes there |
|---|---|
| `~/.config/pen/config.toml` | Personal tools, network rules, hide patterns, GitHub tokens and environment variables |
| `~/.config/pen/home/` | Shared agent settings, instructions and shell config |
| `~/.local/state/pen/<key>/home/` | Each repo's [sandbox home](#sandbox-home), written by the agent: logins, transcripts, history and caches |
| `~/.cache/pen/` | Caches every repo's sandbox shares, such as the NuGet cache (`nuget/`). Safe to delete while no session runs |
| `.pen/config.toml` | Project tools, network rules, hide and replace rules, ports, Docker and GitHub owner |
| `.pen/Dockerfile` | Extra software the project needs |

Pen creates `~/.config/pen/` on first run and `~/.cache/pen/` on the first session. On macOS it excludes the cache from Time Machine. Both config files use TOML and reject unknown keys. Keep secrets in your user config, never in `.pen/`.

The `allow`, `deny`, `tools` and `hide` lists add together across files. Edits take effect at the next session. To change network rules in running sessions, use `pen allow` and `pen deny`.

Keep frequently used tools and shared agent settings in user config. Use `.pen/` for the setup a project needs. For example:

```toml
# .pen/config.toml
tools = ["go"]
allow = ["docs.example.com"]
ports = [5173]
hide = [".env", "secrets/"]
```

Run `pen init` for a commented starting point. Review it before committing, then see [project approvals](#approving-project-settings).

### Logins and API keys

Log in inside the sandbox, once per repo. For Claude, start `pen claude` and follow its prompts. For Codex, run `pen codex login --device-auth`.

To pass an API key or token instead, put it under `[env]` in your user config. Every session receives these values. `[env]` can't set `LD_*` variables or `GCONV_PATH`, `GETCONF_DIR`, `HOSTALIASES`, `LOCPATH`, `MALLOC_TRACE`, `NLSPATH`, `RESOLV_HOST_CONF` or `TZDIR`, because glibc would read the files they name while the sandbox starts as root.

```toml
# ~/.config/pen/config.toml
[env]
CLAUDE_CODE_OAUTH_TOKEN = "…"
```

Run `claude setup-token` to get a Claude token for this setup.

### GitHub

For private repos, create a fine-grained token for the owner in the `origin` remote:

- Scope it to the repositories you need.
- Give it read-only Contents access.
- Add read-only Issues or Pull requests access if the agent needs those.

Add the token to your user config, keyed by owner:

```toml
# ~/.config/pen/config.toml
[github]
my-org = "github_pat_…"
```

Pen supplies only the selected owner's token to Git and `gh`. To select an owner explicitly, set `github_owner = "my-org"` in project config. An owner different from `origin`'s needs approval.

Pen passes the token's permissions through unchanged, so a write-capable token lets the agent push. Inside the sandbox, Pen rewrites GitHub SSH remotes to HTTPS so Git can use the token. Your host remotes stay as they were.

### Agent config (the home seed)

Put settings you want in every sandbox under `~/.config/pen/home/`, using their usual home-relative paths. For example, `~/.config/pen/home/.codex/AGENTS.md` becomes `~/.codex/AGENTS.md` in the sandbox.

| Agent | Instructions | MCP server settings |
|---|---|---|
| Claude Code | `.claude/CLAUDE.md` | `mcpServers` in `.claude.json` |
| Codex | `.codex/AGENTS.md` | `[mcp_servers.<name>]` in `.codex/config.toml` |
| OpenCode | `.config/opencode/AGENTS.md` | `mcp` in `.config/opencode/opencode.json` |
| Pi | `.pi/agent/AGENTS.md` | `.pi/agent/mcp.json` |

Pen creates a starter seed on first run, including a `.gitconfig` with your Git name and email when it can read them. Edit that file to choose the identity for sandbox commits. Your host signing keys and credential helpers aren't copied.

Seed files replace matching sandbox files on each start. If you remove a seed file, its last sandbox copy stays. Known credential files, Docker settings and `.git` entries are skipped. For Claude's `.claude.json`, only the `mcpServers` map is applied, preserving login state.

You can link individual skills or settings directories into the seed. Pen copies their contents, so sandbox edits don't change the originals. See [Home seed](home-seed.md) for examples, link restrictions and Claude project memory.

### Sandbox home

Inside the sandbox, `~` is `/home/agent`. On the host it's `~/.local/state/pen/<key>/home/`, one per repo, where `<key>` is `pen-<directory name>-<hash>`. A repo's linked worktrees and concurrent sessions share it. It holds agent logins, transcripts, memory, shell history and caches such as Go modules and `~/.cargo`, and it stays until `pen clean` removes it.

Run `pen home` in the repo to find the directory on the host, even if your config has errors. The command doesn't create or change the home. If it doesn't exist yet, Pen prints the path with a note that the first session will create it. Scripts can capture the path from stdout, with notes and warnings sent separately to stderr.

To run a program named `home` in the sandbox, use `pen run home`.

You can read and copy files from the home on the host, but [treat them as untrusted](limitations.md#the-sandbox-home) because the agent wrote them. Keep host Git, IDEs and Git-aware shell prompts out of the directory. At session end, and when you run `pen home`, Pen warns about Git repos found by its limited scan of the home and agent config directories. To put your own settings in, use the [home seed](#agent-config-the-home-seed) rather than editing the home.

### Project settings

Commit `.pen/config.toml` to share tools, network rules and other project settings. Tokens and `[env]` belong in your user config and aren't accepted in project config.

#### Starting with `pen init`

`pen init` writes a commented `.pen/config.toml` and leaves an existing file in place. It looks up to three directories deep, skipping common build and dependency directories, and suggests:

- tools for .NET, Go, Rust and Java
- hide rules for files such as `.env`, private keys and `secrets/`, while leaving examples such as `.env.example` visible
- Docker and replacement settings, as comments

Review the file before committing it.

#### Approving project settings

A checkout can contain settings someone else wrote. Pen asks before a session uses any of these from `.pen/`:

- new allowed domains
- tools and tool versions, with the domains they add
- `docker = true`
- a `github_owner` different from `origin`'s owner
- a `.pen/Dockerfile` and its build context

Port forwarding, deny rules, hiding and replacement need no approval.

```sh
pen trust --list    # show pending requests
pen trust           # show the requests and ask for approval
pen trust --yes     # approve all pending requests without prompting
```

Approvals are stored per checkout. Before asking, Pen reuses matching approvals from one other checkout of the same repo and prints `approved in <path>: …`. A new worktree with the same setup can start without another prompt. Pen asks about any remaining requests and never combines approvals from multiple checkouts.

`pen trust --list` reports only what still needs approval and changes nothing. It describes reusable approvals on stderr, so stdout can be empty. Without a terminal, a session or `pen trust` can proceed when existing or reusable approvals cover every request. Review any remaining requests first. For scripts, `pen trust --yes` approves all pending requests without prompting.

`pen init` creates no approvals. `pen allow <domain>` without `--global` saves and approves the rule for that checkout.

<details>
<summary>How approvals carry between checkouts</summary>

Pen matches each request against one other checkout's stored approvals:

- a domain as written or under an approved wildcard (`*` covers only another `*` request, since a named domain can reach private addresses too)
- a tool at the same version, with all the domains the request asks for
- the same `github_owner` or `docker = true`
- a Dockerfile build context with the same hash, checked on a private copy

The source checkout must also approve everything this checkout already approves, except an older Dockerfile context being replaced. This prevents creating a combination you haven't approved together. Pen uses the eligible checkout that covers the most requests, breaking ties by path order. Plain Git leaves a removed worktree's approvals available for reuse, but `pen worktree remove` deletes them.

If another Pen command changes this checkout's approvals during a prompt and the source no longer covers them, Pen records nothing and asks you to retry, unless this checkout already approves everything requested.

</details>

#### Extra software with a Dockerfile

Add `.pen/Dockerfile` for software that isn't available as a [tool](tools.md):

```dockerfile
FROM pen:latest
RUN apt-get update && apt-get install -y --no-install-recommends postgresql-client \
 && rm -rf /var/lib/apt/lists/*
```

`FROM pen:latest` includes your selected tools. Pen starts your requested program or shell instead of the Dockerfile's `CMD`. If the Dockerfile sets `USER` for build steps, switch back to `USER root` at its end: Pen's entrypoint starts as root and switches to your user itself.

**Build steps have direct network access, outside the session allowlist.** Pen shows the Dockerfile and a private snapshot of its build context for review, then builds from that approved snapshot. The context is `.pen/`, excluding `config.toml`. Changes to the context need another approval.

### Hiding files from the agent

Use `hide` in user or project config to show empty, read-only files or directories in the sandbox. Use `replace` in project config to show a read-only copy of a different file instead. Neither changes the files on the host.

```toml
# .pen/config.toml
hide = [".env", "secrets/", "**/*.pem"]
replace = { ".env" = ".pen/agent.env" }
```

This hides files named `.env`, directories named `secrets`, and PEM files at any depth. The project-root `.env` shows the contents of `.pen/agent.env` instead. Create that file yourself with safe values, and make sure the target already exists. A replacement wins over a hide rule for the same file, but a file inside a hidden directory can't be replaced.

Hide patterns match paths like this:

- A slash at the start or in the middle anchors the match to the project root.
- A trailing slash matches directories.
- `*` and `?` match within a path segment, and `**` as its own segment spans directories.
- Matching ignores case.

Pen reports what it hid or replaced when the session starts. These mounts have [filesystem limits and gaps](limitations.md#hidden-and-replaced-files), and Docker-in-Docker can bypass them.

<details>
<summary>Detailed pattern and replacement rules</summary>

- Character classes, backslashes, comments, negation, empty segments and `.` or `..` segments are invalid in hide patterns. Pen refuses patterns that hide the whole project or explicitly target `.git` or the top-level `.pen/`.
- A matched symlink can hide its target inside the project. Pen leaves links to outside the project or to missing paths alone. Hide patterns don't traverse symlinked directories. Read startup warnings for hard links, paths that couldn't be listed, and filesystem case or Unicode behavior.
- The replacement target and source are project-relative paths. Both must be regular files reached without symlinks. The target must be outside `.git/` and `.pen/`. The source must be outside `.git/`, visible under the hide rules, at most 1 MB, and have no other hard links. Pen copies it at session start.
- Use the inline `replace = { … }` form above, or put a `[replace]` table after all top-level keys. If you have a `.pen/Dockerfile`, a source in `.pen/` is part of the approved build context.
- A hide or replace mount can't overlap a mount Pen uses to protect Git. Pen allows up to 1,000 hide and replace mounts together. Hide a directory to cover its contents with one mount.

</details>

## Tools

Node LTS, npm, Python, pip, uv, Git and C build tools are in every session. Add other toolchains for one session with `--tool`, or every time with `tools` in config:

```sh
pen tools                     # list what's available
pen --tool go claude
pen --tool dotnet:10 codex
```

Pen offers .NET, Go, Rust, Java and CodeGraph as tools. See [tools and agents](tools.md) for versions, agent pinning, Node and Python packages, and setup notes for each toolchain.

## Dev servers

Forward a port, start the server inside the sandbox bound to `0.0.0.0`, and open it on the host:

```sh
pen --port 5173 claude
# inside the sandbox:
npx vite --host 0.0.0.0
# on the host: http://localhost:5173
```

Pen binds the same port on host loopback. Repeat `--port` for several ports, or set `ports = [5173]` in `.pen/config.toml` to forward it every time. Run `pen ps` to see active ports.

If a port is already in use, an explicit `--port` fails, while a configured port is skipped with a warning.

For ASP.NET Core on port 5000, forward `--port 5000` and set `ASPNETCORE_URLS=http://0.0.0.0:5000` inside the sandbox.

## Docker-in-Docker

For Testcontainers, Compose or image builds, give the session its own Docker daemon with `pen --docker claude`. To make it the project default, set `docker = true` in `.pen/config.toml`.

**The agent controls a privileged daemon in this mode.** It can bypass Git protections and file-hiding mounts. Enable it only for projects that need it. See [Docker-in-Docker limitations](limitations.md#docker-in-docker-and-the-git-protections).

The main checkout and each linked worktree can run one `--docker` session at a time. To work beside a running `--docker` session, open a shell in it with [`pen attach`](#attaching-to-a-running-session), which shares its daemon, or start the second session in a [linked worktree](worktrees.md). Each keeps its images and other daemon data in a separate Docker volume. Disk use grows with each checkout that uses `--docker`. Moving a worktree or deleting it with plain Git leaves its volume behind. Use `pen worktree remove` to remove both, even if the directory is already gone, or `pen clean` to reset the home and all of the repo's Docker data.

Pen sets `DOCKER_HOST` and configures the Docker client so child containers and builds use the session proxy. You can use `docker` normally. If a script passes `-H`, use the exact value of `$DOCKER_HOST` (`tcp://dind-<hash>:2375`). Hard-coding `tcp://dind:2375` misses the proxy configuration. Published ports are reachable at `dind:<port>` inside the sandbox.

- Bind-mount sources resolve inside the daemon, not the sandbox. Only the project, `/tmp` and `/var/tmp` are shared at the same paths, as the colon-separated `$PEN_DOCKER_SHARED` lists (ambiguous if the project path contains `:`). Copy anything else under one of them first, and don't bind-mount from `~`. The temp dirs are in memory: what the agent and the containers it bind-mounts them into write there shares one 4 GB budget for `/tmp` and 1 GB for `/var/tmp`. An `[env]` `TMPDIR` pointing elsewhere defeats the sharing.
- Add service names to `NO_PROXY` when containers need to talk to each other.
- On rootful Linux, pass `--user` when child containers need to write to the checkout as you.
- Except under rootless Docker, also pass `--user` when child containers write under `/tmp` or `/var/tmp`. The agent can't remove or replace what a root container leaves there, except directly inside a directory the agent created.

## Upgrading and cleaning up

### Update Pen itself

From a source checkout, run `git pull` and `cli/install.sh`. If you installed a release binary, download the new archive from [Releases](https://github.com/mmonteleone/pen/releases) and replace `pen`. Once Homebrew packages are available, use `brew upgrade pen` for a Homebrew installation. If the bundled base image files changed, the next session rebuilds the image.

<details>
<summary>Upgrading from builds that stored homes in Docker volumes</summary>

Older builds stored sandbox homes and NuGet caches in Docker volumes (`<key>_home` and `<key>_nuget`). Pen now creates [host directories](#configuration) and doesn't migrate those volumes. You'll need to log in again, but the home seed still supplies your shared settings. Preserve any old transcripts or settings you need before `pen clean`, which removes the old volumes along with current sandbox data.

</details>

### Update agents and tools

Run `pen upgrade` to rebuild the base image and pull newer proxy and Docker-in-Docker images. It rebuilds the tools and agents from your config and from the current project's approved tools and Dockerfile. Other combinations rebuild on their next use. Agents set to `latest` refresh, and exact pins stay pinned. Use `pen upgrade --no-cache` to bypass the build cache. Logins, config and the Pen CLI version stay as they were.

### Clean up

`pen clean` and `pen clean --stale` show what they'll remove and ask before deleting sandbox data or old images.

| Command | Removes |
|---|---|
| `pen clean` | This repo's [sandbox home](#sandbox-home), including agent logins and shell history, plus the Docker-in-Docker data of its main checkout and every worktree, and any temp volumes left by earlier `--docker` sessions |
| `pen clean --stale` | Sandbox homes, volumes, approvals, logs and project images left by moved or deleted projects, plus tool images built on an older base |
| Delete `~/.cache/pen/nuget` by hand | The NuGet cache every repo's sandbox shares, to reset it. Do it while no session runs |

`pen clean` keeps project files, personal config, project approvals, blocked-domain logs and the shared NuGet cache. It applies across worktrees and refuses to run while a session or `pen sign` is active in the repo.

Before running `pen clean --stale`, mount any external drives that hold projects, since a missing mount looks like a deleted project. Pen lists state it can't identify so you can review it manually.

#### Projects with an unfinished session

`pen clean --stale` skips a moved or deleted project whose session hasn't ended, because its saved copies of protected Git files may be the only good ones. **Keep its session files until you've recovered those copies.**

1. Exit the agent if it's still running.
2. If possible, restore the project to its recorded path and run `pen clean` there to finish recovery. Decline the cleanup prompt if you want to keep the sandbox.
3. If you can't put the project back, use the paths Pen prints to save the protected copies and compare them with the project's Git files. Then follow the printed cleanup steps. This manual path skips Pen's Git check.

If Pen reports an unreadable session, check its permissions and retry.

## Commands

Run `pen --help` for the full CLI help or `pen <subcommand> --help` for one command.

| Command | What it does |
|---|---|
| `pen [options] [command…]` | Open a shell or run a program in the sandbox |
| `pen run [options] [--] <command…>` | Run a program explicitly, including one named like a Pen subcommand |
| `pen attach [--session <id>] [<command…>]` | Open a shell or run a program in a [running session](#attaching-to-a-running-session) |
| `pen ps`, `pen ls`, `pen list` | List sessions, ports, tools and egress mode across projects, marking paused sessions and those with attached shells |
| `pen home` | Print the path of this repo's [sandbox home](#sandbox-home) on the host and warn about Git repos in it |
| `pen worktree list`, `pen worktree ls` | List this repo's main checkout and [worktrees](#worktrees), with each one's branch and whether a session runs there |
| `pen worktree add <path> [-b <branch> \| --detach] [<commit-ish>]` | Create a linked [worktree](#worktrees), pausing the repo's sessions for the Git calls |
| `pen worktree remove <path> [--force]`, `pen worktree rm` | Remove a linked [worktree](#worktrees) and its Docker-in-Docker volume and approvals, pausing the repo's sessions for the Git call |
| `pen tools` | List available tools, agents and their default versions |
| `pen init` | Create a project config from a template and detected settings |
| `pen allow` | List domains blocked in the last seven days that are still restricted |
| `pen allow --defaults` | List the built-in allowed domains |
| `pen allow <domain…> [--global]` | Save and apply allow rules |
| `pen deny` | List denied domains and affected allow rules |
| `pen deny <domain…> [--global]` | Save and apply deny rules |
| `pen trust`, `pen trust --list`, `pen trust --yes` | Review or approve requested project settings |
| `pen sign [<base>]` | Sign unpushed commits with your host key |
| `pen upgrade [--no-cache]` | Rebuild the base, agent and tool images |
| `pen clean [--stale]` | Reset this sandbox or clear stale state across projects |

| Option | Short | Applies to |
|---|---|---|
| `--docker` | `-d` | Sessions |
| `--port <port>` | `-p` | Sessions, repeatable |
| `--tool <name[:version]>` | `-t` | Sessions, repeatable |
| `--global` | `-g` | `allow`, `deny` |
| `--yes` | `-y` | `trust` |
| `--no-header` | | `ps`, `worktree list` |

Write short options separately, as in `pen -d -p 5173 claude`.

## Output

Pen writes data to stdout: tables, listings, paths and help. The exception is the listing `pen clean --stale` shows before it asks to remove anything, which goes to stderr with the prompt. Errors, warnings, notes, hints and prompts go to stderr. When there's nothing to list, Pen says so on stderr and leaves stdout empty, so scripts can read stdout alone.

Messages on stderr start with `pen:`. `pen: error:` means the command didn't do what you asked. `pen: warning:` means it did, but there's a risk you should know about. The exception is a skipped item: `pen clean --stale` warns for each project it skips, and exits 1 if it skipped any. Other `pen:` lines are notes. Lines indented under a message give its details, and an indented line starting with `hint:` suggests what to run next.

`pen ps` and `pen worktree list` print tables that start with an uppercase header row. On a terminal they align their columns with spaces. When their output goes to a file or another program they separate fields with tabs instead, so each line splits cleanly. Either way they escape control characters in paths, branches and commands. Pass `--no-header` to either command to leave out the header row. Nothing else changes.

Pen exits 0 when the command did what you asked, 2 for a usage error and 1 for other failures. A session exits with its command's exit status.

Headings (table headers, listing titles and help sections) are in capitals. On a terminal, Pen also colors them and message labels. It never colors output sent to a file or another program. Set `NO_COLOR` to any non-empty value, or `TERM=dumb`, to turn color off.

## Differences from running on the host

- Pasting images into the sandboxed agent is unsupported. Save images in the project and give the agent their paths.
- The sandbox's terminal is `TERM=xterm`. Pen passes your `COLORTERM` through, so agents still use your terminal's full color range. Set `COLORTERM` under `[env]` to override it.
- Forward ports to reach sandbox servers from your browser. See [dev servers](#dev-servers).
- The proxy carries HTTP and HTTPS only. GitHub SSH remotes are rewritten to HTTPS.
- Use current time zone names such as `America/Los_Angeles`. To use a legacy name such as `US/Pacific`, select the [.NET tool](tools.md#net), which includes `tzdata-legacy`, or install that package in a [project Dockerfile](#extra-software-with-a-dockerfile).
