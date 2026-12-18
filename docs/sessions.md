# Sessions

Start a session at the root of your project. To run tests or inspect files alongside an agent, open a second terminal and use `pen attach`. For parallel tasks that need separate files, use [worktrees](worktrees.md).

- [Running a session](#running-a-session)
- [Attaching to a running session](#attaching-to-a-running-session)
- [Git in the sandbox](#git-in-the-sandbox): [signing](#commit-signing), [worktrees](#worktrees), [submodules](#submodules), [repos cloned inside the project](#repos-cloned-inside-the-project), [linked worktrees of outside repos](#linked-worktrees-of-repos-outside-the-project)
- [Tools](#tools), [dev servers](#dev-servers), and [Docker-in-Docker](#docker-in-docker)
- [Pen's proxy](#pens-proxy): [privileges](#the-proxys-privileges), [its image](#the-proxys-image), [offline use](#offline-use), and [platforms](#platforms)
- [Differences from running on the host](#differences-from-running-on-the-host)

## Running a session

You can start with a plain directory or a repo root. Pen refuses your home directory and subdirectories of a Git repo. You don't need a Dockerfile or `.pen/` config.

```sh
pen claude                  # or: pen codex, pen opencode, pen pi
pen                         # interactive shell
pen run npm ci              # run one command
pen attach                  # open another shell in this directory's running session
pen ps                      # list sessions across projects (from the host)
```

**Agents run with permission prompts off.** Pen mounts the current directory read-write at its host path, so changes appear immediately and paths in build output match. Save your work before you start.

The first session builds the image and installs the agent. Log in inside the sandbox when prompted. Linked worktrees of the same repo share [logins, settings, and caches](configuration.md#sandbox-home). A plain `pen` starts a new sandbox with bash, zsh, or fish to match your host's `$SHELL`, falling back to bash.

You can keep using host Git in an existing checkout under the [usual precautions](limitations.md#git-during-and-after-a-session). **With [`--docker`](#docker-in-docker), keep host Git, IDE Git integrations, and Git-aware prompts out of the repo and all its worktrees until every Docker-in-Docker session ends.**

Ctrl-C goes to the program inside the sandbox. When the program and any attached commands exit, Pen lists blocked domains and reports Git warnings, including how to restore repos it moved aside. Read the `pen: warning:` lines and any recovery instructions before reviewing changes on the host.

### Options and arguments

- Put Pen's options before the program name. Pen passes everything after that name to the program, so `pen --tool go claude --help` shows Claude's help.
- Use `pen run` when a program shares a name with a Pen subcommand, such as `pen run clean`. Options can follow `run`, as in `pen run --docker claude`.
- Use `pen run --` before a program name that begins with a dash.

### When Pen pauses the agent

If the terminal stops responding, check `pen ps` for `(paused)`. Pen checks [the proxy](#pens-proxy) about once a second and pauses the agent and any Docker-in-Docker daemon when the proxy falls behind or stops responding. This can happen during startup, a restart, a large `npm install`, or when the proxy can't watch the whole project. `pen attach` waits for the pause to end. For pauses longer than about 3 seconds, Pen explains why and tells you when work resumes.

Pen restarts a proxy that exits or stops answering. It ends the session in the following cases.

- The proxy stops three times. Crashes, out-of-memory kills, and stops from inside the sandbox count.
- The pause reaches two minutes, or ten minutes while the proxy scans the project or catches up.
- The proxy spends ten seconds unable to move a `.git` aside. This can happen when a container in a `--docker` session clones a repo as root under rootful Docker.
- Someone moves, renames, or replaces the project directory.

If the proxy runs out of watches, raise `fs.inotify.max_user_instances` and `fs.inotify.max_user_watches` on the machine running Docker. On macOS, that's the OrbStack or Docker Desktop VM. If the project contains more than 4,096 `.git` files for submodules and linked worktrees, start in a smaller folder. See [what happens while the proxy is down](limitations.md#when-the-proxy-stops).

## Attaching to a running session

Use `pen attach` to run tests, inspect files, or start a dev server in the agent's container as the same user.

```sh
pen attach                      # a shell in the session running in this directory
pen attach npm test             # run the tests and return their exit code
pen attach --session <id>       # connect from anywhere using an ID from pen ps
```

Put `--session` before the command. Everything from the command's name on goes to the command unchanged. Use `pen attach --` before a command whose name begins with a dash. Without a command, the shell matches your host's `$SHELL`, as with a plain `pen`.

### Which session

By default, Pen looks for a session rooted in the current directory or a parent. If it can't select one, check the session state.

- **None running here.** Run `pen ps` for the IDs, then `pen attach --session <id>` from anywhere.
- **Several running here.** Pen lists each one's ID, age, and command. Pick one with `--session`.
- **The session is starting or ending.** Try again in a moment. An attach made just as the session starts waits up to 90 seconds for its agent to start.
- **The agent has exited.** Existing shells can keep running, but you can't attach a new one.
- **The host `pen` process exited.** Exit any attached shells, then run `pen true` in the project to finish cleanup.
- **It was started by an older Pen.** Restart the session to attach to it.

### What the attached command gets

The command starts in your current directory if it's inside the project, or at the project root otherwise. It shares the agent's mounts, `/tmp`, sandbox home, network rules, and any Docker-in-Docker daemon.

Pen uses the session's original environment, including proxy settings and `GH_TOKEN`, and passes through your terminal's `COLORTERM`. It rereads `[env]` from `~/.config/pen/config.toml`, so additions and edits apply immediately. Removed variables keep their original values. If Pen can't read the config, it warns and uses the original environment.

### How the session ends

If the agent exits first, Pen reports how many attached commands remain and refuses new connections. It runs the [end check](git-safety.md#at-session-end) once the last command exits. Press Ctrl-C in the session's terminal to end it at once. A background job left behind by an attached shell doesn't hold the session open.

If the original terminal closes while commands are attached, the session may outlive it. Run `pen ps` to see what's still running.

- **Hangup or SIGTERM.** Pen stops the agent and waits for attached commands to exit. A second hangup or SIGTERM removes the container immediately.
- **The host `pen` process was killed.** The container keeps running. The last `pen attach` to exit stops the agent if needed and runs cleanup. [Closing a herdr pane](herdr.md#exit-the-agent-before-closing-its-pane) can kill Pen this way.

`pen ps` marks abandoned sessions `(pen exited)` or `(pen exited, N attached)`. Below the table, it lists pending checks and [saved copies awaiting recovery](git-safety.md#when-a-check-or-restore-fails).

If you missed the final warnings, wait for attached commands to exit and run `pen true` in the project to finish cleanup. Before using host Git, look for `….pen-quarantine` files in the project and, after a `--docker` session, in its Git directory too. If Pen says **"git wasn't checked: don't run git here"**, [inspect the repo by hand](git-safety.md#when-a-check-or-restore-fails).

<details>
<summary>Less common cases</summary>

- If the agent ignores the stop request, Pen waits even after attached shells exit. A second hangup or SIGTERM ends the session.
- If a killed session's last `pen attach` is killed too, nothing ends the session until the next Pen command in the project. Meanwhile `pen ps` lists it marked `(pen exited)`, and warns that its containers may still be running. Run `pen true` there.
- If the session ends under an attached command, `pen attach` reports that the session ended and exits non-zero.
- `pen worktree add` and `pen worktree remove` pause the repo's `--docker` sessions, attached commands included. If you attach during the pause, your command starts when the session resumes.

</details>

### Signals and exit codes

`pen attach` exits with its command's status. On a terminal, Ctrl-C and Ctrl-\ go through it to the command. A hangup, SIGTERM, SIGINT, or SIGQUIT sent to `pen attach` itself is passed on. After a hangup or SIGTERM, `pen attach` waits up to 5 seconds for the command to exit, then detaches from it, warning that it may still be running. A signal that arrives before the command starts cancels it. One that arrives while it's starting is held until it starts, for up to 105 seconds, with a note if it has to wait.

<details>
<summary>Pipelines and interrupted commands</summary>

Without a terminal (`pen attach make | tee log`, or a script), Ctrl-C reaches `pen attach`, Docker's exec client, and the rest of the pipeline together. Pen passes it on to the command, but the client stops relaying output at once, so anything printed after that is lost. Ctrl-\ also makes the client print a Go stack dump. The same happens when a signal goes to the whole process group or terminal, as when a pane closes.

After a signal, `pen attach` can't always tell whether Docker's client exited early or the command finished. It warns that the command may still be running and returns 128 plus the first signal number if the client exits with any of these statuses.

- 0
- 128 plus the number of any signal `pen attach` received
- 2 after SIGQUIT

If you kill `pen attach` with SIGKILL, its command can keep running without warning. The session waits for that command even if the agent has exited.

</details>

## Git in the sandbox

Agents can fetch, commit, branch, merge, and rebase. Set up remotes, hooks, and submodules on the host between sessions. The Git filter blocks writes to config and hooks inside `.git`, so commands such as `git remote add` and hook installers can fail. [Hooks in the working tree](git-safety.md#at-session-start) are still writable.

If Pen refuses a split or sparse index, set `core.splitIndex` and `index.sparse` to `false` and run `git status` on the host before starting Pen.

[The Git filter](#pens-proxy) blocks individual writes, usually with `Permission denied`. Some restrictions protect you when you resume a Git operation or display a prompt on the host.

| Operation | Restriction |
|---|---|
| Rebase | No `git rebase --exec` or `exec` lines in the interactive todo list |
| Rebase, cherry-pick, or revert | Only Git's built-in merge strategies. Git runs custom strategies as programs |
| `git am` and `git rebase --apply` | Only whitespace handling, context (`-C`), path depth (`-p`), and `--reject` options |
| Rebase state | Files a shell prompt reads, such as `head-name`, must contain text Git would write |

The filter adds overhead to Git commands. Most working-tree files bypass it, except in submodule checkouts. Everyday commands take a few tens of milliseconds longer, and adding thousands of new files at once takes three to six times as long (`git add` of 5,000 files takes about 5 seconds on macOS with OrbStack). If the agent's Git fails with `Stale file handle`, host Git replaced a file it was reading: run it again.

After the session, read Pen's warnings, review the changes and commits, and push from the host. If Pen was killed, run `pen true` in that checkout **before using host Git** and follow any [recovery instructions](git-safety.md#at-session-end).

### Commit signing

To sign unpushed commits with your host key, wait for all sessions in the repo to end. `pen sign` refuses while a session runs in this checkout or a folder containing it. An agent in another worktree can still change shared refs while you sign.

```sh
pen sign
git push
```

`pen sign` signs commits since the current branch's upstream, or since `origin/HEAD` if there's no upstream. Use `pen sign <base>` to choose the base. Pen keeps trees, authors, and messages, but recreated commits get new hashes, and the old ones stay in the reflog. It refuses to rewrite commits already on a remote branch, or to run from a detached HEAD.

For SSH signing, set `gpg.ssh.allowedSignersFile` in your global Git config to a file outside the repo, using an absolute path or `~/…`. Pen verifies the signatures it creates with your global Git settings. If it can't verify them, it may sign those commits again on the next run.

### Worktrees

Give each parallel task its own checkout. From the host, run `pen worktree add ../myrepo-feature -b feature`, then start a session in `../myrepo-feature`. Use `pen worktree list` to see which checkouts have running sessions.

Save any work you need before running `pen worktree remove ../myrepo-feature`. Removal keeps the branch and deletes the checkout, including ignored files, Docker data, and approvals for that worktree. The repo's sandbox home and Git history are shared.

Pen pauses the repo's `--docker` sessions for worktree changes. See [Worktrees](worktrees.md) for when to use plain Git, checkout differences, and recovery.

### Submodules

Initialize submodules on the host with `git submodule update --init --recursive` before starting Pen. Agents can work and commit inside an initialized submodule, but can't touch anything named `.git` in it or move its checkout. If Pen refuses a submodule with its own `.git` directory, run `git submodule absorbgitdirs` on the host. Pen supplies only the selected GitHub owner's token, so private submodules under another owner need their own access.

Add, remove, and update submodules between sessions where you can. If you add or initialize a submodule during a session, the agent has read-only access and the proxy starts protecting it in the next session. When host Git removes or replaces a submodule's checkout during a session, as `git submodule update` or switching branches can, Pen pauses the agent for a second or two while the proxy protects it again.

### Repos cloned inside the project

You can start Pen in a plain folder of clones or a repo with nested clones such as `vendor/lib`. Agents can commit in each clone. The proxy protects each clone's `.git` and blocks changes to its config and hooks. The agent can't move the clone. The limit is 100 Git directories across the project, submodules, and clones.

Clone, remove, or re-clone repos between sessions. Pen moves aside the `.git` of a new clone even if you created it on the host. Nested clones get the same checks for [config includes](git-safety.md#config-includes) and [hook paths](git-safety.md#at-session-start) as the main repo.

Pen names any unsupported repos at startup and refuses to start if it finds any of the following.

- a clone with submodules, or with its own linked worktrees inside it: run Pen in that clone instead
- a repo inside a submodule's checkout
- a `.git` symlink, a bare repo, or a `.git` file other than the project's own worktrees and submodules or a [linked worktree of a repo outside it](#linked-worktrees-of-repos-outside-the-project)
- a `.git` with a `commondir`, a repo inside it, a split or sparse index, or a symlink for its config, hooks, or worktrees
- a clone on a file system that doesn't record when a directory was made, or on an overlay file system (see [platforms](#platforms))

`pen sign` and `pen worktree remove` leave clones in place, but refuse while there's one a session wouldn't serve, such as a clone a `.gitmodules` entry names. Start a session to see why, then fix it or move it.

### Linked worktrees of repos outside the project

You can start Pen in one linked worktree or in a folder containing linked worktrees from several repos. A worktree's `.git` file can lead to its repo directly, or through one symlink in a directory outside the project.

Each repo counts once toward the limit of 100 Git directories. The proxy serves each repo's `.git` at its original path. Agents can commit, branch, stash, rebase, and bisect, so verify shared refs before checking them out on the host.

The filter protects config, hooks, other worktrees' state, and each worktree's `.git` file. Agents can't add, move, or remove worktrees.

Without `--docker`, you can add and remove worktrees on the host while a session runs. If you add one inside the folder, Pen keeps it only if the session already serves its repo. Restart the session to give the agent access. A `--docker` session moves aside the `.git` file of any new worktree in the folder, so add them between Docker-in-Docker sessions.

Pen refuses to start in a folder with:

- a worktree whose `.git` file goes through more than one symlink, a symlink inside the project or in a directory holding it, or a `.` or `..` after another name
- a worktree of a bare repo, or one with submodules, unless the project is that worktree
- a repo whose `.git` is under a directory the sandbox replaces with its own, such as `/tmp` on Linux
- any of the repo problems listed for clones

See [limitations](limitations.md#linked-worktrees-and-nested-clones) for the remaining gaps.

## Tools

Node LTS, npm, Python, pip, uv, Git, and C build tools are in every session. Add other toolchains for one session with `--tool`, or every time with `tools` in config:

```sh
pen tools                     # list what's available
pen --tool go claude
pen --tool dotnet:10 codex
```

Pen offers .NET, Go, Rust, Java, and CodeGraph as tools. See [tools and agents](tools.md) for versions, agent pinning, Node and Python packages, and setup notes for each toolchain.

## Dev servers

Forward a port, start the server inside the sandbox bound to `0.0.0.0`, and open it on the host:

```sh
pen --port 5173             # open a sandbox shell
# inside that shell:
npx vite --host 0.0.0.0
# on the host: http://localhost:5173
```

Pen binds the same port on host loopback. Repeat `--port` for several ports, or set `ports = [5173]` in `.pen/config.toml` to forward it every time. Run `pen ps` to see active ports.

If a port is already in use, an explicit `--port` fails, while a configured port is skipped with a warning.

For ASP.NET Core on port 5000, forward `--port 5000` and set `ASPNETCORE_URLS=http://0.0.0.0:5000` inside the sandbox.

## Docker-in-Docker

For Testcontainers, Compose, or image builds, give the session its own Docker daemon with `pen --docker claude`. To make it the project default, set `docker = true` in `.pen/config.toml`.

**The agent controls a privileged daemon in this mode.** It can bypass Git protections, file-hiding mounts, and protected paths. Enable it only for projects that need it. See [Docker-in-Docker limitations](limitations.md#docker-in-docker-and-the-git-protections).

Keep host Git, IDE Git integrations, and Git-aware prompts out of the project, its clones, and all worktrees of the affected repos until every `--docker` session ends. Pen saves protected Git files at startup and [checks the repo at exit](git-safety.md#at-session-end). `pen worktree add` and `remove` pause these sessions.

### Sharing a daemon

Each checkout can run one `--docker` session at a time. Use [`pen attach`](#attaching-to-a-running-session) to share its daemon or start another session in a [linked worktree](worktrees.md).

Each checkout keeps its images and daemon data in a separate Docker volume. Moving a worktree or deleting it with plain Git leaves the volume behind. Use `pen worktree remove` to remove both, even if the directory is already gone. `pen clean` resets the home and Docker data for the **whole repo**.

### Networking and mounts

Pen sets `DOCKER_HOST` and configures the Docker client so child containers and builds use the session proxy. You can use `docker` normally. If a script passes `-H`, use the exact value of `$DOCKER_HOST` (`tcp://dind-<hash>:2375`). Hard-coding `tcp://dind:2375` misses the proxy configuration. Published ports are reachable at `dind:<port>` inside the sandbox.

Add service names to `NO_PROXY` when containers need to talk to each other.

The daemon starts with a second proxy, `proxy-dind`, which adds a few seconds to startup. Ordinary recursive binds (`docker run -v "$PWD:$PWD"` or a Compose bind) use the same Git filter as the agent. In a folder of linked worktrees, also bind each worktree's repo at its original path. Those repos are read-only through the filter.

- The daemon resolves bind-mount sources. It shares only the project, `/tmp`, and `/var/tmp` with the agent at the same paths. `$PEN_DOCKER_SHARED` lists them separated by colons. For example, `docker run -v "$(mktemp -d):/x"` and test fixtures under `$TMPDIR` work, unless `[env]` points `TMPDIR` elsewhere. Copy anything else under one of the shared paths before mounting it, and don't bind-mount from `~`.
- The shared temp directories are in memory. The agent and the containers that mount them share 4 GB for `/tmp` and 1 GB for `/var/tmp`.
- On rootful Linux, pass `--user` when child containers need to write to the checkout as you.
- Except under rootless Docker, also pass `--user` when child containers write under `/tmp` or `/var/tmp`. The agent can't remove or replace what a root container leaves there, except directly inside a directory the agent created.

## Pen's proxy

Each session runs `pen-proxy` in a container named after the session with the suffix `-proxy`. The proxy has four jobs.

- Route [outbound traffic](network.md) to allowed domains.
- Filter Git writes through a FUSE filesystem mounted over each `.git` directory and submodule checkout. An empty read-only directory covers each mount point at startup until the filter is ready.
- Watch the project and move aside new repos. [Host renames](limitations.md#renames-on-the-host) can briefly expose a Git directory.
- Apply live network rules and report whether it's ready so Pen can [pause the agent](#when-pen-pauses-the-agent) when needed.

The proxy shares the agent's process namespace, so the agent can see and signal its processes (see [when the proxy stops](limitations.md#when-the-proxy-stops)). In a `--docker` session, a second one, proxy-dind, runs the Git filter alone for the daemon's containers.

### The proxy's privileges

Mounting the filter in the agent's container takes privileges nothing else needs, so the proxy drops them before it serves anything:

- The container starts as root with only the capabilities its start script uses (`SETUID`, `SETGID`, `SETPCAP`, `SYS_ADMIN`, and `SYS_CHROOT`), `/dev/fuse`, a read-only root file system, and `no-new-privileges`.
- The script mounts the filter through `pen-mount`, a small static helper that mounts only over the directories Pen planned, then becomes your user with no capabilities and starts `pen-proxy`.
- The proxy runs without an AppArmor profile, since Docker's default profile refuses the FUSE mount on hosts such as Ubuntu and Debian. The agent's container keeps Docker's default profile.
- Every program in the image is executable but not readable, so the agent, even as the same user, can't trace them or read their memory through `/proc`. That needs the kernel setting `fs.suid_dumpable` at 0 or 2, or the proxy [refuses to start](troubleshooting.md#linux-the-proxy-reports-fssuid_dumpable-is-1-on-the-host).

### The proxy's image

Release binaries pin a proxy image by digest (`ghcr.io/mmonteleone/pen-proxy@sha256:…`). The release notes list the digest. See [Releasing](../CONTRIBUTING.md#releasing) to verify provenance for `linux/amd64` and `linux/arm64`. If Docker lacks the image, the next session or `pen upgrade` pulls it. A source installation uses the local image built by `cli/install.sh`.

Only the host environment variable `PEN_PROXY_IMAGE` can override the built-in reference. See [troubleshooting](troubleshooting.md#pen-cant-get-its-proxy-image) if Pen can't get the image.

### Offline use

After installing or updating Pen, start a session online in the project with the same agent, tools, and `--docker` option you plan to use offline. This prepares the base, tools, project, proxy, and any Docker-in-Docker images. Avoid `docker image prune -a` before going offline because it removes images that no container is using.

### Platforms

Pen requires Docker with Compose v2. We've tested OrbStack and Docker Desktop on macOS, and rootful and rootless Docker on Linux. The Linux CLI needs glibc 2.34 or later.

Check these requirements on the machine or VM running Docker.

- Linux 5.6 or later, with FUSE (`/dev/fuse`)
- `fs.suid_dumpable` at 0 or 2, as [above](#the-proxys-privileges)
- cgroup v2 under rootless Docker so Pen can [pause the agent](#when-pen-pauses-the-agent)
- enough inotify instances and watches for the proxy to watch the whole project

Pen works on APFS and Linux filesystems such as ext4. [Nested clones](#repos-cloned-inside-the-project) and [repos that own linked worktrees](#linked-worktrees-of-repos-outside-the-project) need a filesystem that records directory creation times. Pen won't serve those repos on an overlay filesystem. The project directory itself can be on an overlay if Pen can copy it to the writable layer at startup.

On macOS, [renaming a parent directory on the host](limitations.md#renames-on-the-host) can briefly expose a repo's Git directory to the agent.

## Differences from running on the host

- Pasting images into the sandboxed agent is unsupported. Save images in the project and give the agent their paths.
- The sandbox's terminal is `TERM=xterm`. Pen passes your `COLORTERM` through, so agents still use your terminal's full color range. Set `COLORTERM` under `[env]` to override it.
- Forward ports to reach sandbox servers from your browser. See [dev servers](#dev-servers).
- The proxy carries HTTPS to port 443 and plain HTTP to port 80 only. GitHub SSH remotes are rewritten to HTTPS.
- Use current time zone names such as `America/Los_Angeles`. To use a legacy name such as `US/Pacific`, select the [.NET tool](tools.md#net), which includes `tzdata-legacy`, or install that package in a [project Dockerfile](configuration.md#extra-software-with-a-dockerfile).
