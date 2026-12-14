# Sessions

This page covers starting agents, working beside them, and the Git workflow around a session. For settings that persist between sessions, see [configuration](configuration.md). For network rules, see [network](network.md).

- [Running a session](#running-a-session)
- [Attaching to a running session](#attaching-to-a-running-session)
- [Git in the sandbox](#git-in-the-sandbox): [signing](#commit-signing), [worktrees](#worktrees), [submodules](#submodules), [repos cloned inside the project](#repos-cloned-inside-the-project), [linked worktrees of outside repos](#linked-worktrees-of-repos-outside-the-project)
- [Tools](#tools), [dev servers](#dev-servers), and [Docker-in-Docker](#docker-in-docker)
- [Pen's proxy](#pens-proxy): [privileges](#the-proxys-privileges), [its image](#the-proxys-image), [offline use](#offline-use), and [platforms](#platforms)
- [Differences from running on the host](#differences-from-running-on-the-host)

## Running a session

Run Pen from the root of your project or repo. No `.pen/` config or Dockerfile is required:

```sh
pen claude                  # or: pen codex, pen opencode, pen pi
pen                         # interactive shell
pen run npm ci              # run one command
pen attach                  # open another shell in this directory's running session
pen ps                      # list sessions across projects (from the host)
```

Pen mounts the current directory at the same path inside the sandbox, so paths in errors and build output match the host. It also works in a plain directory with no Git repo. It refuses a subdirectory of a repo, and your home directory. The first session builds the sandbox image and installs the agent you named. Log in inside the sandbox when prompted. Logins, settings, and caches persist across sessions and across linked worktrees of the same repo.

A plain `pen` opens bash, zsh, or fish to match your host's `$SHELL`, falling back to bash.

Each `pen` starts a new sandbox. To work beside a running agent in its sandbox, use [`pen attach`](#attaching-to-a-running-session) from another terminal.

**Project files are live and agents run with permission prompts off.** Host Git, IDE Git integrations, and Git-aware prompts can keep running in the checkout beside a session, since Pen's proxy refuses the agent's Git writes that would make them run its code. [`--docker`](#docker-in-docker) sessions are the exception: keep host Git out of the checkout and all its worktrees until every `--docker` session ends. See [what Pen protects](limitations.md#git-during-and-after-a-session).

Ctrl-C goes to the program inside the sandbox. When the program exits, Pen ends the session and reports blocked domains and Git warnings: the repos the proxy moved aside while the session ran, with how to put each back, any repo the session's end moved aside, and after a `--docker` session the results of its Git check. Warnings start with `pen: warning:`, with any paths and commands indented below. Read them before you review files or commits on the host.

### Options and arguments

- Put Pen's options before the program name. Pen passes everything after that name to the program, so `pen --tool go claude --help` shows Claude's help.
- Use `pen run` when a program shares a name with a Pen subcommand, such as `pen run clean`. Options can follow `run`, as in `pen run --docker claude`.
- Use `pen run --` before a program name that begins with a dash.

### When Pen pauses the agent

[Pen's proxy](#pens-proxy) guards `.git` only while it runs, so Pen checks it about once a second and pauses the agent, and a `--docker` session's daemon, whenever the proxy isn't ready: while it starts or restarts, doesn't answer, is held up, catches up with a burst of changes such as a large `npm install`, or can't watch the whole project. Pen says why, and again when the agent carries on, except for pauses shorter than about 3 seconds. While the agent is paused, its terminal doesn't respond, `pen ps` shows `(paused)`, and `pen attach` waits.

Pen restarts a proxy that has exited or stopped answering. It ends the session, saying why, if:

- the proxy has stopped 3 times, by crashing, running out of memory, or being killed or stopped from inside the sandbox
- the agent has been paused for 2 minutes, or 10 while the proxy catches up
- the proxy still can't move aside a `.git` it found after 10 seconds, as when a container in a `--docker` session clones into the project as root under rootful Docker
- the project directory is renamed, moved, or replaced

If the proxy can't watch the whole project, raise `fs.inotify.max_user_instances` and `fs.inotify.max_user_watches` on the machine that runs Docker (OrbStack's or Docker Desktop's VM on macOS). A project with more than 4,096 `.git` files (submodules' and linked worktrees') is too big to watch: start in a smaller folder. See [when the proxy stops](limitations.md#when-the-proxy-stops) for what a stop leaves uncovered.

## Attaching to a running session

`pen attach` runs a shell, or one command, in a session that's already running: in its agent's container, as the agent's user. Use it to run tests, look around, or start a dev server beside the agent without starting a second sandbox.

```sh
pen attach                      # a shell in the session running in this directory
pen attach npm test             # one command; its exit code is pen attach's
pen attach --session <id> …     # a session by its pen ps ID, from any directory
```

Put `--session` before the command. Everything from the command's name on goes to the command unchanged. Use `pen attach --` before a command whose name begins with a dash. Without a command, the shell matches your host's `$SHELL`, as with a plain `pen`.

### Which session

Without `--session`, `pen attach` picks the running session whose project directory is the current directory or one it's in, so a subdirectory of the project works too. Pen refuses rather than guess:

- **None running here.** Run `pen ps` for the IDs, then `pen attach --session <id>` from anywhere.
- **Several running here.** Pen lists each one's ID, age, and command. Pick one with `--session`.
- **The session is starting or ending.** Try again in a moment. An attach made just as the session starts waits up to 90 seconds for its agent to start.
- **Its agent has exited.** The session is ending, so nothing new can attach, even while other attached shells keep it up.
- **Its Pen has exited** (it was killed). Run `pen true` in the project once no shells are attached, to end it.
- **It was started by an older Pen.** Restart the session to attach to it.

### What the attached command gets

- **Working directory:** the current directory when it's inside the session's project directory, otherwise the project directory.
- **Env:** the env the session started with, including proxy settings and the `GH_TOKEN` approved at the start, plus `COLORTERM` from your terminal. Pen reads `[env]` from `~/.config/pen/config.toml` again and applies it on top, so variables you've added or changed since then take effect. One you've removed keeps its start-time value. If the config can't be read, Pen warns and uses the start-time values.
- **Everything else** the agent has: the project mount, `/tmp`, the sandbox home, the allowlist, and, in a `--docker` session, its Docker daemon.

### How the session ends

A session runs until its agent and every attached command have exited. If the agent exits first, the session's terminal shows how many attached shells are still running and waits for them, refusing new attaches. The session ends once the last one exits, with its usual [end check](git-safety.md#at-session-end). Press Ctrl-C in the session's terminal to end it at once. A background job left behind by an attached shell doesn't hold the session open.

If the session's own Pen goes away while shells are attached, the session keeps running:

- **Its terminal closes, or it gets SIGTERM.** Pen stops only the agent. The attached shells keep running, and the session's Pen ends the session a moment after the last one exits. A second hangup or SIGTERM removes the container and ends everything at once. Closing its pane in [herdr](herdr.md#exit-the-agent-before-closing-its-pane) also kills Pen, as in the next case.
- **It's killed outright.** The container keeps running, and the session still [counts as running](limitations.md#git-during-and-after-a-session). When the last `pen attach` exits, it ends the session the way `pen true` would, stopping the agent if it's still running.

Either way, the session's end warnings go to a terminal you may have closed. Once `pen ps` no longer lists shells attached to the session, run `pen true` in the project to finish any leftover cleanup, which also ends the session if `pen ps` still marks it `(pen exited)`. Then look for `….pen-quarantine` files in the project, and after a `--docker` session in its Git directory too, before using host Git. If a warning says **"git wasn't checked: don't run git here"**, [inspect the repo by hand](git-safety.md#when-a-check-or-restore-fails).

`pen ps` lists running sessions, and marks those whose Pen exited before it could end them `(pen exited)`, or `(pen exited, N attached)` while shells are attached. Their containers may still be running. After the table, it warns of each session whose end check is still pending and each `--docker` session kept open for its [saved copies](git-safety.md#when-a-check-or-restore-fails), with what to do.

<details>
<summary>Less common cases</summary>

- An agent that ignores the stop keeps the session's Pen waiting after the attached shells exit, until a second hangup or SIGTERM.
- If a killed session's last `pen attach` is killed too, nothing ends the session until the next Pen command in the project. Meanwhile `pen ps` lists it marked `(pen exited)`, and warns that its containers may still be running. Run `pen true` there.
- If the session ends under an attached command, `pen attach` reports that the session ended and exits non-zero.
- `pen worktree add` and `pen worktree remove` pause the repo's `--docker` sessions, attached commands included. A `pen attach` to one started meanwhile waits for it to resume before its command starts.

</details>

### Signals and exit codes

`pen attach` exits with its command's status. On a terminal, Ctrl-C and Ctrl-\ go through it to the command. A hangup, SIGTERM, SIGINT, or SIGQUIT sent to `pen attach` itself is passed on. After a hangup or SIGTERM, `pen attach` waits up to 5 seconds for the command to exit, then detaches from it, warning that it may still be running. A signal that arrives before the command starts cancels it. One that arrives while it's starting is held until it starts, for up to 105 seconds, with a note if it has to wait.

<details>
<summary>Without a terminal, and killed attaches</summary>

Without a terminal (`pen attach make | tee log`, or a script), Ctrl-C reaches `pen attach`, Docker's exec client, and the rest of the pipeline together. Pen passes it on to the command, but the client stops relaying output at once, so anything printed after that is lost. Ctrl-\ also makes the client print a Go stack dump. The same happens when a signal goes to the whole process group or terminal, as when a pane closes.

Once `pen attach` has had a signal, it can't tell the client's early exit from the command's own. So an exit of 0, of 128 plus the number of a signal it got, or of 2 after SIGQUIT makes it exit with 128 plus the first signal's number and warn that the command may still be running in the session.

If `pen attach` is killed outright (SIGKILL), whatever it started keeps running until it exits or the session ends, and nothing reports it. While it runs, a session whose agent has exited keeps waiting for it.

</details>

## Git in the sandbox

Agents can fetch, commit, branch, merge, and rebase. Git config and hooks are read-only to them, so set up remotes, hooks, and submodules on the host, including commands such as `git remote add` and hook installers. Use [`pen worktree add` and `pen worktree remove`](#worktrees) to manage checkouts while sessions run. Pen refuses to start in a repo with a split or sparse index (`core.splitIndex`, `index.sparse`), which it can't read: set both to `false` and run `git status` on the host first.

[Pen's proxy](#pens-proxy) refuses a hazardous write as the agent's Git makes it, so the Git command fails, usually with `Permission denied`, and nothing reaches the host. Besides changes to config and hooks, it refuses:

- `git rebase --exec`, and `exec` lines in an interactive rebase's todo list, which continuing the rebase on the host would run there
- a rebase, cherry-pick, or revert with a merge strategy that isn't one of Git's own, which Git runs as a program
- `git am` and `git rebase --apply` options other than whitespace handling, context (`-C`), path depth (`-p`), and `--reject`, some of which write anywhere
- rebase state files that a shell prompt prints, such as `head-name`, holding text Git wouldn't write there

Working-tree files don't go through the proxy, so only Git slows down. Everyday commands take a few tens of milliseconds longer, and adding thousands of new files at once takes three to six times as long (`git add` of 5,000 files takes about 5 seconds on macOS with OrbStack). If the agent's Git fails with `Stale file handle`, host Git replaced a file it was reading: run it again.

When the agent's work is done:

1. Read Pen's warnings.
2. Review the changes and commits on the host.
3. Optionally run [`pen sign`](#commit-signing), once no session runs in that checkout or a folder holding it.
4. Push from the host.

If Pen was killed, run `pen true` from that checkout to finish recovery. After a `--docker` session, do so before using host Git, and if Pen reports a cleanup or check failure, follow its recovery advice. See [session-end checks and recovery](git-safety.md#at-session-end).

### Commit signing

After all sessions end, sign the agent's unpushed commits with your host signing key:

```sh
pen sign
git push
```

`pen sign` signs commits since the current branch's upstream, or since `origin/HEAD` if there's no upstream. Use `pen sign <base>` to choose the base. Pen keeps trees, authors, and messages, but recreated commits get new hashes, and the old ones stay in the reflog. It refuses to rewrite commits already on a remote branch, or to run from a detached HEAD.

For SSH signing, set `gpg.ssh.allowedSignersFile` in your global Git config to a file outside the repo, using an absolute path or `~/…`. Pen verifies the signatures it creates with your global Git settings. If it can't verify them, it may sign those commits again on the next run.

### Worktrees

Use a separate checkout for each parallel task. Pen can create and remove linked worktrees while agents run, pausing the repo's `--docker` sessions for its Git calls. Plain `git worktree add` and `remove` work too while no `--docker` session runs in the repo:

```sh
pen worktree add ../myrepo-feature -b feature
cd ../myrepo-feature
pen claude
# after exiting this worktree's agent and saving any work you need:
cd ../myrepo
pen worktree remove ../myrepo-feature
```

Run `pen worktree list` to see each checkout's branch and whether a session runs there. Worktrees share Git data, agent logins, and home caches. Each has its own project settings and Docker-in-Docker data, with matching project approvals carried over automatically.

Put worktrees beside the repo. Removing a worktree deletes its checkout, including ignored files, along with its Docker data and approvals. The branch stays. Pen refuses removal while a session runs in that worktree. While a `--docker` session runs in the repo, keep other host Git commands for after it ends.

See [Worktrees](worktrees.md) for command options, what is shared, checkout differences, and recovery.

### Submodules

Initialize submodules on the host with `git submodule update --init --recursive` before starting Pen. Agents can work and commit inside an initialized submodule, but can't touch anything named `.git` in it or move its checkout. If Pen refuses a submodule with its own `.git` directory, run `git submodule absorbgitdirs` on the host. Pen supplies only the selected GitHub owner's token, so private submodules under another owner need their own access.

Add, remove, and update submodules between sessions where you can. One you add or initialize during a session is read-only to the agent and unprotected until the next session. When host Git removes or replaces a submodule's checkout during a session, as `git submodule update` or switching branches can, Pen pauses the agent for a second or two while the proxy protects it again.

### Repos cloned inside the project

Pen can start in a repo with other repos cloned inside it, such as `vendor/lib`, or in a plain folder of clones, such as a workspace of a few dozen repos. The proxy serves each clone's `.git` as it serves the project's own, so agents can commit in each clone but can't change its config or hooks, or move it. Pen serves up to 100 git dirs in all, counting the project's, its submodules', and its clones'.

Only the repos there at the start are served. Pen moves aside the `.git` of a repo cloned during the session, by the agent or on the host, so clone, remove, or re-clone nested repos between sessions. A clone's config includes and `core.hooksPath` get the same [checks](git-safety.md#at-session-start) as the project's own.

Pen serves only plain clones, and refuses to start, naming each, with:

- a clone with submodules, or with its own linked worktrees inside it: run Pen in that clone instead
- a repo inside a submodule's checkout
- a `.git` symlink, a bare repo, or a `.git` file other than the project's own worktrees and submodules or a [linked worktree of a repo outside it](#linked-worktrees-of-repos-outside-the-project)
- a `.git` with a `commondir`, a repo inside it, a split or sparse index, or a symlink for its config, hooks, or worktrees
- a clone on a file system that doesn't record when a directory was made, or on an overlay file system (see [platforms](#platforms))

`pen sign` and `pen worktree remove` leave clones in place, but refuse while there's one a session wouldn't serve, such as a clone a `.gitmodules` entry names. Start a session to see why, then fix it or move it.

### Linked worktrees of repos outside the project

Pen can also start in a linked worktree, or in a plain folder of linked worktrees of repos outside it, such as a workspace a script makes by running `git worktree add` in a few dozen repos. A worktree's `.git` file can lead to its repo directly, or through one symlink in a directory outside the project.

The proxy serves each repo's `.git` at its own path. Agents can commit, branch, stash, rebase, and bisect in each worktree, which moves the repo's shared branches and refs, so check what a ref points at before you check it out on the host. They can't change the repo's config or hooks, other worktrees' state, or the worktree's `.git` file, or add, move, or remove worktrees. Each repo counts once towards the limit of 100 git dirs.

Host Git can add and remove worktrees of those repos while sessions run. One added inside the folder during a session without `--docker` stays if the session serves its repo, though the agent can't use it until its next session. A `--docker` session moves aside the `.git` file of any worktree added inside the folder, so add them between `--docker` sessions.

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
pen --port 5173 claude
# inside the sandbox:
npx vite --host 0.0.0.0
# on the host: http://localhost:5173
```

Pen binds the same port on host loopback. Repeat `--port` for several ports, or set `ports = [5173]` in `.pen/config.toml` to forward it every time. Run `pen ps` to see active ports.

If a port is already in use, an explicit `--port` fails, while a configured port is skipped with a warning.

For ASP.NET Core on port 5000, forward `--port 5000` and set `ASPNETCORE_URLS=http://0.0.0.0:5000` inside the sandbox.

## Docker-in-Docker

For Testcontainers, Compose, or image builds, give the session its own Docker daemon with `pen --docker claude`. To make it the project default, set `docker = true` in `.pen/config.toml`.

**The agent controls a privileged daemon in this mode.** It can bypass Git protections and file-hiding mounts. Enable it only for projects that need it. See [Docker-in-Docker limitations](limitations.md#docker-in-docker-and-the-git-protections).

The daemon gets its own proxy, proxy-dind, which serves the same git dirs to its containers. A container that binds the project the usual way (`docker run -v "$PWD:$PWD"`, a Compose bind) finds Git working there with the agent's refusals, never the real repo. In a folder of linked worktrees, it also needs each worktree's repo bound at the same path, and gets it read-only. A `--docker` session takes a few seconds longer to start, since Pen starts the daemon and proxy-dind first.

Containers can still reach the real git dirs through a non-recursive bind or from a privileged container. So a `--docker` session also saves protected Git files at its start and [checks the repo at its end](git-safety.md#at-session-end), and `pen worktree add` and `remove` pause it. Keep host Git out of the project and its clones until it ends, and in a folder of linked worktrees, out of those worktrees' repos too.

The main checkout and each linked worktree can run one `--docker` session at a time. To work beside a running `--docker` session, open a shell in it with [`pen attach`](#attaching-to-a-running-session), which shares its daemon, or start the second session in a [linked worktree](worktrees.md). Each checkout keeps its images and other daemon data in its own Docker volume, so disk use grows with each checkout that uses `--docker`. Moving a worktree or deleting it with plain Git leaves its volume behind. Use `pen worktree remove` to remove both, even if the directory is already gone, or `pen clean` to reset the home and all of the repo's Docker data.

Pen sets `DOCKER_HOST` and configures the Docker client so child containers and builds use the session proxy. You can use `docker` normally. If a script passes `-H`, use the exact value of `$DOCKER_HOST` (`tcp://dind-<hash>:2375`). Hard-coding `tcp://dind:2375` misses the proxy configuration. Published ports are reachable at `dind:<port>` inside the sandbox.

- Bind-mount sources resolve inside the daemon, not the sandbox. Only the project, `/tmp`, and `/var/tmp` exist at the same paths in both, as the colon-separated `$PEN_DOCKER_SHARED` lists. So `docker run -v "$(mktemp -d):/x"` and test fixtures under `$TMPDIR` work, unless `[env]` points `TMPDIR` elsewhere. Copy anything else under one of the shared paths before mounting it, and don't bind-mount from `~`.
- The shared temp directories are in memory. The agent and the containers that mount them share 4 GB for `/tmp` and 1 GB for `/var/tmp`.
- Add service names to `NO_PROXY` when containers need to talk to each other.
- On rootful Linux, pass `--user` when child containers need to write to the checkout as you.
- Except under rootless Docker, also pass `--user` when child containers write under `/tmp` or `/var/tmp`. The agent can't remove or replace what a root container leaves there, except directly inside a directory the agent created.

## Pen's proxy

Each session runs Pen's proxy, `pen-proxy`, in its own container beside the agent's, named after the session with `-proxy` at the end. It:

- **Carries the agent's network traffic**, as its only route out, to the domains you allow (see [network](network.md)).
- **Serves the repo's git dirs** through its git filter, a FUSE file system mounted over each `.git` and submodule checkout in the agent's container. Git works as usual, but the filter refuses writes that would make host Git run the agent's code. Where the filter isn't mounted, the agent finds an empty read-only directory, never the real repo.
- **Watches the project** and moves aside a `.git` the agent makes, within moments.
- **Answers Pen**, for live [`pen allow` and `pen deny`](network.md) updates and the checks that [pause the agent](#when-pen-pauses-the-agent).

The proxy shares the agent's process namespace, so the agent can see and signal its processes (see [when the proxy stops](limitations.md#when-the-proxy-stops)). In a `--docker` session, a second one, proxy-dind, runs the git filter alone for the daemon's containers.

### The proxy's privileges

Mounting the filter in the agent's container takes privileges nothing else needs, so the proxy drops them before it serves anything:

- The container starts as root with only the capabilities its start script uses (`SETUID`, `SETGID`, `SETPCAP`, `SYS_ADMIN`, and `SYS_CHROOT`), `/dev/fuse`, a read-only root file system, and `no-new-privileges`.
- The script mounts the filter through `pen-mount`, a small static helper that mounts only over the directories Pen planned, then becomes your user with no capabilities and starts `pen-proxy`.
- The proxy runs without an AppArmor profile, since Docker's default profile refuses the FUSE mount on hosts such as Ubuntu and Debian. The agent's container keeps Docker's default profile.
- Every program in the image is executable but not readable, so the agent, even as the same user, can't trace them or read their memory through `/proc`. That needs the kernel setting `fs.suid_dumpable` at 0 or 2, or the proxy [refuses to start](troubleshooting.md#linux-the-proxy-reports-fssuid_dumpable-is-1-on-the-host).

### The proxy's image

A release of Pen names the image it runs by digest, `ghcr.io/mmonteleone/pen-proxy@sha256:…`, built for `linux/amd64` and `linux/arm64` and published with a build provenance attestation (see [Releasing](../CONTRIBUTING.md#releasing) for how to verify it). The release notes name the digest. When Docker doesn't have the image, the next session or `pen upgrade` pulls it, saying `pulling Pen's proxy image …`. A Pen built from source runs the image `cli/install.sh` built for it, and never pulls one.

Only Pen's build chooses the image, or `PEN_PROXY_IMAGE` in the environment you start `pen` in, never `.pen/` or your user config. See [troubleshooting](troubleshooting.md#pen-cant-get-its-proxy-image) if Pen can't get it.

### Offline use

A session needs its images in Docker before it starts: Pen's base image, the tools image for the tools you select, the project layer from a `.pen/Dockerfile`, the proxy image, and, with `--docker`, the Docker-in-Docker image. Pen builds or pulls each the first time it's needed, which takes the network. To work offline, start a session with the same tools (and `--docker`, if you use it) while you're online, after installing or updating Pen. `docker image prune -a` removes images no container is using, the proxy image among them, so avoid it before going offline.

### Platforms

Pen is tested on macOS with OrbStack and Docker Desktop, and on Linux with rootful and rootless Docker. Other runtimes haven't been tested. The machine or VM that runs Docker needs:

- Linux 5.6 or later, with FUSE (`/dev/fuse`)
- `fs.suid_dumpable` at 0 or 2, as [above](#the-proxys-privileges)
- under rootless Docker, cgroup v2, which [pausing the agent](#when-pen-pauses-the-agent) needs
- enough inotify instances and watches for the proxy to watch the whole project

Pen has been tested with projects on APFS and on Linux disk file systems such as ext4. [Nested clones](#repos-cloned-inside-the-project) and [linked worktrees' repos](#linked-worktrees-of-repos-outside-the-project) need a file system that records when a directory was made, which most do, and can't be on an overlay file system, as when the machine's root is one. The project folder itself can be on an overlay, as long as Pen can copy it up when the session starts. On macOS, renaming a directory on the host above a served repo [can briefly expose its git dir](limitations.md#renames-on-the-host).

## Differences from running on the host

- Pasting images into the sandboxed agent is unsupported. Save images in the project and give the agent their paths.
- The sandbox's terminal is `TERM=xterm`. Pen passes your `COLORTERM` through, so agents still use your terminal's full color range. Set `COLORTERM` under `[env]` to override it.
- Forward ports to reach sandbox servers from your browser. See [dev servers](#dev-servers).
- The proxy carries HTTPS to port 443 and plain HTTP to port 80 only. GitHub SSH remotes are rewritten to HTTPS.
- Use current time zone names such as `America/Los_Angeles`. To use a legacy name such as `US/Pacific`, select the [.NET tool](tools.md#net), which includes `tzdata-legacy`, or install that package in a [project Dockerfile](configuration.md#extra-software-with-a-dockerfile).
