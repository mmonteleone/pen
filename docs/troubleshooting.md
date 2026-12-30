# Troubleshooting

Look for the `pen:` message and any indented `hint:` line. If a session disappeared, check `pen ps` before using host Git.

| When | Common problems |
|---|---|
| [Starting a session](#starting-a-session) | [Directory refused](#pen-refuses-to-run-in-this-directory) · [Approvals](#pen-asks-to-approve-project-settings-or-wont-start-without-a-terminal) · [Proxy startup](#the-sessions-proxy-doesnt-start) |
| [During a session](#during-a-session) | [Failed requests](#a-download-or-api-call-fails) · [`pen watch` notifications](#pen-watch-doesnt-notify) · [Shared settings](#a-repo-doesnt-pick-up-my-shared-settings) · [Git errors](#git-in-the-sandbox-says-permission-denied-or-stale-file-handle) · [Dev servers](#i-cant-reach-the-dev-server-from-the-host) |
| [Docker-in-Docker](#docker-in-docker) | Bind mounts, networking, concurrent sessions |
| [After a session](#after-a-session) | [Closed terminal](#pen-was-killed-or-its-terminal-or-pane-closed) · [Recovery commands](#pen-printed-a-recovery-command) · [Protected paths](#pen-warned-about-a-path-i-protect) · [Quarantine](#pen-quarantine-files-appeared) |

## Starting a session

### Pen refuses to run in this directory

Pen runs from the root of a project or repo. It refuses a subdirectory of a Git repo (`… is inside the git repo at …: run pen from the repo root`), your home directory, and directories that overlap Pen's own config, state, or cache. `cd` to the repo root and try again.

It also refuses a project with a nested repo it can't serve, naming it and why. See [repos cloned inside the project](sessions.md#repos-cloned-inside-the-project). On an overlay file system, Pen needs to copy the project folder up from a lower layer, so check that the folder is yours and the upper layer is writable (see [platforms](sessions.md#platforms)).

### Pen asks to approve project settings, or won't start without a terminal

The project's `.pen/` asks for something that expands access, such as new domains, tools, `docker = true`, or a Dockerfile. Run `pen trust --list` to see what, then `pen trust` to review and approve it. Without a terminal, a session starts only when existing approvals cover every request. See [approving project settings](configuration.md#approving-project-settings).

### The first start is slow

The first session builds the base image and installs the agent and any tools, which can take a few minutes. Later sessions reuse the images. A new tool combination or a `pen upgrade` builds again.

### A port is already in use

Run `pen ps` to see whether another session uses that port. If you requested it with `--port`, free the port or choose another one before restarting. If it came from project config, Pen warns and starts the session without forwarding that port. See [dev servers](sessions.md#dev-servers).

### Pen refuses because of a session that's still open

Check `pen ps` for the session named in the warning. Exit its agent and any attached shells. If the session shows `(pen exited)`, run `pen true` in its project to [finish cleanup](#after-a-session).

### Pen hasn't finished checking for repos a sandbox made

Pen can't start until [checks](git-safety.md#at-session-end) finish in the project, its parents, and its subdirectories.

| Message | What to do |
|---|---|
| `pen is still checking …` | Wait for cleanup to finish, then try again. |
| `pen couldn't check all of the project …` or `pen couldn't finish checking the project's Git …` | Fix the problem named in the preceding warning, then run `pen true` in the project. |
| `pen hasn't finished checking a directory that holds this project or is inside it …` | Run `pen true` in the named directory. If it's gone, run `pen clean --stale` for recovery instructions. |

### A session won't start because of a repo it would serve

A session in a folder of clones or linked worktrees refuses to start while `pen sign`, `pen clean`, or `pen worktree remove` runs in one of the repos it would serve. A `--docker` session also waits for `pen worktree add` or `remove` there, for up to 10 minutes. Let the command finish, then start the session again.

### Pen can't use its record of the sandbox home

Pen keeps `home-manifest.json` beside each repo's [sandbox home](sandbox-home.md) and, during an update, `home-pending.json`. If one is damaged or unreadable, Pen refuses to start rather than risk overwriting your files. Move the file it names aside and start again.

- **Without `home-manifest.json`,** Pen treats the home as one it hasn't seen. Shared files the sandbox deleted come back, and files identical to a shared one follow it again.
- **Without `home-pending.json`,** files from the interrupted update may stay the repo's own until you [reset them](sandbox-home.md#go-back-to-the-shared-version).

Pen also refuses if the home has gone missing, is a link, or belongs to another user. The message says how to fix it.

### A start waits for another session of the repo

Sessions in one repo start one at a time. If Pen prints `waiting for another session of this repo to finish starting`, let the first one finish or press Ctrl-C to stop waiting. Pen gives up after ten minutes. If the first start is stuck, end it.

### Pen can't get its proxy image

- **Release binary.** Pen pulls the proxy image if Docker doesn't have it. If the pull fails, check that Docker can reach `ghcr.io`.
- **Source install.** Run `cli/install.sh` again if Docker lost the local image, for example after `docker image prune -a`.
- **Custom image.** If you set `PEN_PROXY_IMAGE`, check that Docker has the image or can pull it.

### The session's proxy doesn't start

If Pen reports `couldn't start the session's proxy`, read Docker's reason at the end of the message. Check that Docker is running and has enough disk space.

If the proxy can't start or mount its Git filter within 60 seconds, Pen prints logs under `the session's proxy reported:`.

- `pen-proxy start:` explains why the proxy refused to start.
- `pen-mount:` reports a mount failure. Check for Linux 5.6 or later and FUSE on the [machine running Docker](sessions.md#platforms). On Linux, use `sudo modprobe fuse` to load the FUSE module.

### The session ends because Pen couldn't pause the agent

`couldn't pause the agent while the session's proxy isn't ready, so the session is ending: …` means Docker failed to pause the agent's container while the proxy was starting or catching up. Under rootless Docker this happens when Docker has no cgroup v2, which pausing needs. See [platforms](sessions.md#platforms).

### Linux: the proxy reports `fs.suid_dumpable is 1 on the host`

The proxy refuses to start when the kernel setting `fs.suid_dumpable` is 1, since its processes would then stay readable by the agent: `pen-proxy start: fs.suid_dumpable is 1 on the host; it must be 0 or 2`. Run `sudo sysctl fs.suid_dumpable=0` (or `2`), and set it in `/etc/sysctl.d/` to keep it after a reboot.

## During a session

### A download or API call fails

Run `pen allow` on the host in the same checkout. It lists recent blocks that still apply. If you trust a listed hostname, run `pen allow <domain>` and retry the request.

To decide the next blocked request before it fails, run [`pen watch`](network.md#decide-while-the-agent-waits) on the host.

If it still fails, check `pen deny` for an overriding rule. The proxy accepts only HTTPS on port 443 and HTTP on port 80. SSH, raw IP addresses, and other ports won't work. [Open egress](network.md#open-egress) also blocks private addresses unless you allow the domain by name. See [proxy responses](network.md#what-a-block-looks-like).

### `pen allow` says the session's proxy has stopped

End the session and start another to restore network access. If the host `pen` process died, the proxy can [stay down after a stop](network.md#if-the-proxy-stops).

### `pen watch` doesn't notify

`pen watch` notifies you only when it asks for an answer, and at most once every 5 seconds.

- **macOS:** allow notifications for your terminal in System Settings. Ghostty shows none while its tab is focused.
- **tmux:** the bell gets through, but the notification needs `set -g allow-passthrough on` (tmux 3.3+), or `all` to notify from a pane that isn't visible (3.4+).
- **Terminal.app, Alacritty, and `TERM=dumb`:** only the bell rings. Ghostty, iTerm2, WezTerm, kitty, and foot show notifications.

### Git in the sandbox says `Permission denied` or `Stale file handle`

- **`Permission denied` in `.git`** usually means the proxy blocked a write, such as a config change, hook installation, or `git rebase --exec`. Make those changes on the host between sessions.
- **`Stale file handle`** means host Git replaced a file while the agent was reading it. Retry the command.

See [Git in the sandbox](sessions.md#git-in-the-sandbox) for the operations Pen restricts.

### The agent stops responding for a moment

Pen pauses the agent while the session's proxy isn't ready, as after a large `npm install`, and says why if it lasts more than about 3 seconds. See [when Pen pauses the agent](sessions.md#when-pen-pauses-the-agent).

### A repo doesn't pick up my shared settings

Run `pen home --explain` in the repo. It shows which files the sandbox changed or deleted, and whether an update is waiting.

- **The sandbox has its own version.** Run `pen home reset <path>` to go back to yours. Agents often save to their settings files, which has this effect.
- **The home seed has the same file.** A file in `~/.config/pen/home/` wins over the one you list in `[home].inherit`.
- **An update is waiting.** Exit every session of the repo, in all its worktrees, then start again.
- **Pen skipped the file.** Read the startup warnings, then check [what Pen leaves out](sandbox-home.md#what-pen-leaves-out) and [which links it follows](sandbox-home.md#links-and-limits).

### The agent asks for permission before running commands

Your own `.claude/settings.json` or `.codex/config.toml` probably replaced Pen's, which turn those prompts off. Add [Pen's settings](sandbox-home.md#pens-defaults) to your version.

### The agent asks for a login in every repo

Each repo has a separate sandbox home and login. If you want every project to receive the same token, add it to `[env]` in your user config. For Claude, use `CLAUDE_CODE_OAUTH_TOKEN` from `claude setup-token`. See [logins and API keys](configuration.md#logins-and-api-keys).

### Git or `gh` can't reach a private repo

Add a [fine-grained GitHub token](configuration.md#github) for the repo's owner under `[github]` in your user config. Start with read-only Contents access. Pen passes only the token for the owner of `origin`, or for `github_owner` in project config. Pen rewrites GitHub SSH remotes to HTTPS inside the sandbox so they can use the token too.

### I can't reach the dev server from the host

Start the session with `--port <n>`, or set `ports` in `.pen/config.toml`, and make the server listen on `0.0.0.0` rather than `localhost`. See [dev servers](sessions.md#dev-servers).

### `npm install -g`, `pip install`, or `go install` doesn't work as expected

The image's Node and system Python are read-only during a session. Use `npx` or project dependencies for Node, and `uv sync` or a virtual environment for Python. `go install` and `cargo install` put commands in `~/go/bin` and `~/.cargo/bin`, which aren't on `PATH`. See [Node and Python](tools.md#node-and-python).

### A toolchain or system package is missing

Add a toolchain with `--tool` or `tools` in config (`pen tools` lists them). For other software, add a [project Dockerfile](configuration.md#extra-software-with-a-dockerfile).

### `pen attach` finds no session

Pen looks for sessions rooted in the current directory or a parent. Run `pen ps` for session IDs, then `pen attach --session <id>` from anywhere. A session whose agent has exited takes no new attaches. See [which session](sessions.md#which-session).

### A hidden file is still visible

Hide rules are matched when the session starts, so files created later aren't hidden. On macOS's default case-insensitive filesystem, another spelling of the name can reach the real file. Hiding the containing directory reduces that risk. With `--docker`, hiding isn't enforced at all. See [hidden and replaced files](limitations.md#hidden-and-replaced-files).

### A pasted image doesn't reach the agent

Pasting images into the sandboxed agent isn't supported. Save the image in the project and give the agent its path.

### The terminal is garbled after the agent exits

An agent can leave the terminal in a mode such as the alternate screen, which can also hide the warnings Pen printed after it. Run `reset`.

## Docker-in-Docker

### A bind mount is empty, or `not a directory`

Bind-mount sources resolve inside the session's Docker daemon, which shares only the project, `/tmp`, and `/var/tmp` with the sandbox. Copy the files under one of those first, and keep `TMPDIR` at its default. See [Docker-in-Docker](sessions.md#docker-in-docker).

### Containers started by the agent can't reach the network or each other

Containers and builds use the session proxy. Check that their domains are allowed. A script that passes `-H` must use `$DOCKER_HOST` exactly. Add service names to `NO_PROXY` when containers talk to each other.

### A second `--docker` session is refused

Each checkout runs one `--docker` session at a time. Open another shell in the running one with `pen attach`, or start the second session in a [linked worktree](worktrees.md).

## After a session

### Pen was killed, or its terminal or pane closed

1. Check `pen ps`. Exit any attached shells so the last one can end the session.
2. Before using host Git, run `pen true` in the project to finish cleanup and any pending checks.
3. Look for `….pen-quarantine` files in the project and its Git directory. Pen doesn't repeat quarantine notices.

See [how the session ends](sessions.md#how-the-session-ends) if an attached command is still running.

### Pen printed "git wasn't checked: don't run git here"

A `--docker` session's Git check couldn't finish. Inspect the repo by hand before using Git on the host. Starting another session doesn't mean it's safe. See [when a check or restore fails](git-safety.md#when-a-check-or-restore-fails).

### Pen printed a recovery command

Run it exactly as printed, on one line. Running parts of it separately could let a Git-aware shell prompt run planted code. Keep the session files until it succeeds, because they may hold the only good copies of protected Git files.

### Pen warned about a path I protect

The path may have changed while the agent could write to it. Your own edits cause this too: an editor that saves by replacing the file, `git pull`, or a branch switch lifts the protection for about a second. Review the file before your tools use it. `git diff` doesn't show ignored files, so open those yourself. See [protected files](limitations.md#protected-files).

### `….pen-quarantine` files appeared

Review the quarantined files before following any restore instructions. Pen can't distinguish a repo you created from one the agent planted.

During a session the proxy renames new `.git` entries to `.git.pen-quarantine-…` and moves aside `HEAD` in bare repos. Pen scans again at exit. After a `--docker` session, it also [checks inside the Git directory](git-safety.md#protected-files-and-quarantine) for changes such as edited config files, new worktree settings, and unexpected repos.

### Sessions show `(paused)` in `pen ps`

Check what was happening when the pause began.

- **Proxy startup or restart.** Pen [resumes the agent](sessions.md#when-pen-pauses-the-agent) once the proxy is ready. If the host `pen` process died during this pause, use `docker ps` to identify the session's agent container. To end that session, run `docker rm -f <agent-container>`, then `pen true` in the project.
- **Interrupted worktree change.** If `pen worktree add` or `remove` stopped while Docker-in-Docker sessions were paused, run `pen true` in the repo to resume them. See [pausing and recovery](worktrees.md#pausing-and-recovery).

### Sessions show `(pen exited)` in `pen ps`

The host `pen` process exited before cleanup. The containers may still be running. With shells attached, the last `pen attach` to exit ends it. Otherwise run `pen true` in the directory the warning names, or `pen clean --stale` if that directory is gone.

### `pen sign` or `pen clean` refuses

Check the sessions named in the refusal. Exit the agents and attached shells, then run `pen true` in each project marked `(pen exited)`.

- `pen sign` refuses while a session runs in the checkout or a folder containing it. Wait for sessions in other worktrees too, since they can move shared refs.
- `pen clean` requires all sessions in the repo to end, including those in a folder of clones or worktrees that includes the repo.
