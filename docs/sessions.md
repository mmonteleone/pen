# Sessions

This page covers starting agents, working beside them, and the Git workflow around a session. For settings that persist between sessions, see [configuration](configuration.md). For network rules, see [network](network.md).

- [Running a session](#running-a-session)
- [Attaching to a running session](#attaching-to-a-running-session)
- [Git in the sandbox](#git-in-the-sandbox): [signing](#commit-signing), [worktrees](#worktrees), [submodules](#submodules), [repos cloned inside the project](#repos-cloned-inside-the-project)
- [Tools](#tools), [dev servers](#dev-servers) and [Docker-in-Docker](#docker-in-docker)
- [Pen's proxy](#pens-proxy): [privileges](#the-proxys-privileges), [its image](#the-proxys-image), [offline use](#offline-use) and [platforms](#platforms)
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

Pen mounts the current directory at the same path inside the sandbox, so paths in errors and build output match the host. It also works in a plain directory with no Git repo. It refuses a subdirectory of a repo, and your home directory. The first session builds the sandbox image and installs the agent you named. Log in inside the sandbox when prompted. Logins, settings and caches persist across sessions and across linked worktrees of the same repo.

A plain `pen` opens bash, zsh or fish to match your host's `$SHELL`, falling back to bash.

Each `pen` starts a new sandbox. To work beside a running agent in its sandbox, use [`pen attach`](#attaching-to-a-running-session) from another terminal.

**Project files are live and agents run with permission prompts off.** Host Git, IDE Git integrations and Git-aware prompts can run in the checkout while sessions run, as Pen's proxy refuses the agent's hazardous writes to `.git` as they're made and moves aside a repo the agent makes, within moments and again at the session's end. With [`--docker`](#docker-in-docker), keep them out of the checkout and all its worktrees until every `--docker` session ends. See [what Pen protects](limitations.md#git-during-and-after-a-session).

Ctrl-C goes to the program inside the sandbox. When the program exits, Pen ends the session and reports blocked domains, the repos the proxy moved aside while the session ran (from the proxy's event log, at most 20 of them, with how to put each back), any repo its end check moved aside, one the agent left in the project that the proxy missed, and after a `--docker` session the warnings of its Git check. The event log keeps two files of 16 MiB each, so after heavy network use the earliest moves may be gone from it, which the warning says: look for `….pen-quarantine` names in the project then. Warnings start with `pen: warning:`, with any paths and commands indented below. Read them before you review files or commits on the host.

### When Pen pauses the agent

Each session's proxy also watches the project, moving aside any `.git` the agent makes, and serves the repo's `.git`, its submodules' checkouts and the `.git` of each [repo cloned inside the project](#repos-cloned-inside-the-project). While the session runs, its Pen checks about once a second that the proxy answers and keeps up. When it doesn't answer within a second, when it was held up since the last check (stopped, or starved of CPU, for more than half a second), when its watcher is starting, behind or can't watch the whole project, or when it's mounting a submodule's checkout again after host Git replaced it, or when the project holds more `.git` files (submodules' and linked worktrees') than its watcher checks again (4096), or when its watcher couldn't move aside a `.git` it found, Pen pauses the agent, and the Docker-in-Docker daemon in a `--docker` session, and says why. In a `--docker` session Pen checks the daemon's own proxy, proxy-dind, which [serves the repo to the daemon's containers](#docker-in-docker), the same way, and pauses both for either. The agent carries on where it was once the proxy is ready again, which Pen also says. A restarted proxy scans the whole project first. Pen doesn't mention a pause shorter than about 3 seconds while the proxy starts, while the watcher catches up, as after a large `npm install`, or while the proxy mounts a directory again after host Git replaced it, as a checkout can, and then doesn't say the agent carries on either, unless the remount counts (in a `--docker` session, past its first 20), which it says as it does any stop that counts.

Pen restarts a proxy that has exited, and one that still doesn't answer at its first check once the agent has been paused for 3 seconds, usually 5 to 6 seconds after it stopped answering. While the agent is paused, its terminal doesn't respond, `pen ps` marks the session `(paused)`, and `pen attach` waits, and in a `--docker` session `pen worktree add` and `pen worktree remove` refuse, until it carries on.

The session ends, saying why, after its proxy (and in a `--docker` session its proxy-dind, the two counted together) has stopped 3 times, or when the agent has been paused for 2 minutes, or for 10 minutes while the watcher scans or catches up, or for 10 seconds while the watcher can't move aside a `.git` it found. The likeliest cause is a repo that a container the agent starts in a `--docker` session clones into the project as root, with rootful Docker on Linux: the watcher runs as you, and can't rename in a directory root owns. Something else on the host can deny the rename too, and the agent can bring it about on purpose. Pen names that `.git`, and the session's end check tries again to move it aside. A project with too many `.git` files ends its session after the 2 minutes, with a hint to start the session in a folder with fewer submodules and linked worktrees. A stop counts when the proxy didn't answer within 2 seconds, was held up, or exited, which something in the sandbox can cause by killing or stopping the proxy or the processes Pen talks to it through, or by making the kernel kill it at [its memory limit](limitations.md#when-the-proxy-stops), which Pen names. Restarts to protect a submodule's checkout again after host Git, a watcher catching up, and a watcher that can't watch don't count (in a `--docker` session, restarts to protect a checkout again count once there have been 20, since containers the agent starts can cause them too), and neither does a stop just after Pen's own check came late, as when the computer wakes from sleep. A watcher that can't watch has run out of inotify instances or watches: raise `fs.inotify.max_user_instances` and `fs.inotify.max_user_watches` on the machine that runs Docker (Docker Desktop's or OrbStack's VM on macOS). See [what this leaves uncovered](limitations.md#when-the-proxy-stops).

The session also ends, within about a second and saying so, when its project dir is renamed, moved or replaced while it runs: Pen can't check a project it can't find, and the session's end check says what that leaves for you to check. See [Git during and after a session](limitations.md#git-during-and-after-a-session).

### Options and arguments

- Put Pen's options before the program name. Pen passes everything after that name to the program, so `pen --tool go claude --help` shows Claude's help.
- Use `pen run` when a program shares a name with a Pen subcommand, such as `pen run clean`. Options can follow `run`, as in `pen run --docker claude`.
- Use `pen run --` before a program name that begins with a dash.

## Attaching to a running session

`pen attach` runs a shell, or one command, in a session that's already running: in its agent's container, as the agent's user. Use it to run tests, look around or start a dev server beside the agent without starting a second sandbox.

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
- **The session is starting or ending.** Try again in a moment. An attach made just as the session starts waits up to 90 seconds for its agent to start.
- **Its agent has exited.** The session is ending, so nothing new can attach, even while other attached shells keep it up.
- **Its Pen has exited** (it was killed). Run `pen true` in the project once no shells are attached, to end it.
- **It was started by an older Pen.** Restart the session to attach to it.

### What the attached command gets

- **Working directory:** the current directory when it's inside the session's project directory, otherwise the project directory.
- **Env:** the env the session started with, including proxy settings and the `GH_TOKEN` approved at the start, plus `COLORTERM` from your terminal. Pen reads `[env]` from `~/.config/pen/config.toml` again and applies it on top, so variables you've added or changed since then take effect. One you've removed keeps its start-time value. If the config can't be read, Pen warns and uses the start-time values.
- **Everything else** the agent has: the project mount, `/tmp`, the sandbox home, the allowlist and, in a `--docker` session, its Docker daemon.

### How the session ends

A session runs until its agent and every attached command have exited. If the agent exits first, the session's terminal shows how many attached shells are still running and waits for them, refusing new attaches. The session ends once the last one exits, with its usual [Git check](git-safety.md#at-session-end). Press Ctrl-C in the session's terminal to end it at once. A background job left behind by an attached shell doesn't hold the session open.

If the session's own Pen goes away while shells are attached, the session keeps running:

- **Its terminal closes, or it gets SIGTERM.** Pen stops only the agent. The attached shells keep running, and the session's Pen ends the session a moment after the last one exits. A second hangup or SIGTERM removes the container and ends everything at once. Closing its pane in [herdr](herdr.md#exit-the-agent-before-closing-its-pane) also kills Pen, as in the next case.
- **It's killed outright.** The container keeps running, and the session still [counts as running](limitations.md#git-during-and-after-a-session). When the last `pen attach` exits, it ends the session the way `pen true` would, stopping the agent if it's still running.

Either way, a `--docker` session's Git check's warnings go to a terminal you may have closed. Before any host Git after one, wait until `pen ps` no longer lists shells attached to the session, run `pen true` in the project to finish any leftover cleanup (and to end the session if `pen ps` still lists it marked `(pen exited)`), and look for `….pen-quarantine` files in the project and its Git directory. If a warning says **"git wasn't checked: don't run git here"**, [inspect the repo by hand](git-safety.md#when-a-check-or-restore-fails).

`pen ps` lists the running sessions, and those whose Pen has exited before it could end them, marked `(pen exited)`, or `(pen exited, N attached)` while shells are attached, whose containers may still be running. After the table it warns of each session whose end check is pending and each `--docker` session kept open for its [saved copies](git-safety.md#when-a-check-or-restore-fails), with what to do. It says `no sessions running` only when no session is open.

<details>
<summary>Less common cases</summary>

- An agent that ignores the stop keeps the session's Pen waiting after the attached shells exit, until a second hangup or SIGTERM.
- If a killed session's last `pen attach` is killed too, nothing ends the session until the next Pen command in the project. Meanwhile `pen ps` lists it marked `(pen exited)`, and warns that its containers may still be running. Run `pen true` there.
- If the session ends under an attached command, `pen attach` reports that the session ended and exits non-zero.
- `pen worktree add` and `pen worktree remove` pause the repo's `--docker` sessions, attached commands included. A `pen attach` to one started meanwhile waits for it to resume before its command starts.

</details>

### Signals and exit codes

`pen attach` exits with its command's status. On a terminal, Ctrl-C and Ctrl-\ go through it to the command. A hangup, SIGTERM, SIGINT or SIGQUIT sent to `pen attach` itself is passed on. After a hangup or SIGTERM, `pen attach` waits up to 5 seconds for the command to exit, then detaches from it, warning that it may still be running. A signal that arrives before the command starts cancels it. One that arrives while it's starting is held until it starts, for up to 105 seconds, with a note if it has to wait.

<details>
<summary>Without a terminal, and killed attaches</summary>

Without a terminal (`pen attach make | tee log`, or a script), Ctrl-C reaches `pen attach`, Docker's exec client and the rest of the pipeline together. Pen passes it on to the command, but the client stops relaying output at once, so anything printed after that is lost. Ctrl-\ also makes the client print a Go stack dump. The same happens when a signal goes to the whole process group or terminal, as when a pane closes.

Once `pen attach` has had a signal, it can't tell the client's early exit from the command's own. So an exit of 0, of 128 plus the number of a signal it got, or of 2 after SIGQUIT makes it exit with 128 plus the first signal's number and warn that the command may still be running in the session.

If `pen attach` is killed outright (SIGKILL), whatever it started keeps running until it exits or the session ends, and nothing reports it. While it runs, a session whose agent has exited keeps waiting for it.

</details>

## Git in the sandbox

Agents can fetch, commit, branch, merge and rebase. Pen's proxy keeps Git config and hooks read-only to them, so set up remotes, hooks and submodules on the host. That includes commands such as `git remote add` and hook installers. Use [`pen worktree add` and `pen worktree remove`](#worktrees) to manage checkouts while sessions run. Pen refuses to start in a repo with a split or sparse index (`core.splitIndex`, `index.sparse`), which it can't read: set both to `false` and run `git status` on the host first.

[Pen's proxy](#pens-proxy) refuses a write as the agent's Git makes it, so the Git command fails, usually with `Permission denied`, and nothing reaches the host. Besides changes to config and hooks, it refuses:

- `git rebase --exec`, and `exec` lines in an interactive rebase's todo list, which continuing the rebase on the host would run there;
- a rebase, cherry-pick or revert with a merge strategy that isn't one of Git's own, which Git runs as a program;
- `git am` and `git rebase --apply` options other than whitespace handling, context (`-C`), path depth (`-p`) and `--reject`, some of which write anywhere;
- rebase state files that a shell prompt prints, such as `head-name`, holding text Git wouldn't write there.

Writing many objects at once is slower through the proxy: on macOS with OrbStack, `git add` of 5,000 new files takes about 5 seconds, about three times as long as without it (on Linux with rootless Docker, about 2 seconds, five to six times as long), while everyday commits, switches and `git status` take a few tens of milliseconds longer. Working-tree files don't go through the proxy, except in submodules' checkouts. When host Git replaces a file in `.git` just as the agent's Git reads it, as a `git gc` on the host can, the agent's command may fail with `Stale file handle`: run it again.

A submodule you add or initialize on the host while a session runs is read-only to that session's agent: its Git can read the submodule's repo but not commit there until the next session. Nor does Pen protect the checkout of one you add then, as it does the others: the agent can move or remove it.

When the agent's work is done:

1. After a `--docker` session, read Pen's warnings.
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

`pen sign` signs commits since the current branch's upstream, or since `origin/HEAD` if there's no upstream. Use `pen sign <base>` to choose the base. Pen keeps trees, authors and messages, but recreated commits get new hashes, and the old ones stay in the reflog. It refuses to rewrite commits already on a remote branch, or to run from a detached HEAD.

For SSH signing, set `gpg.ssh.allowedSignersFile` in your global Git config to a file outside the repo, using an absolute path or `~/…`. Pen verifies the signatures it creates with your global Git settings. If it can't verify them, it may sign those commits again on the next run.

### Worktrees

Use a separate checkout for each parallel task. Pen can create and remove linked worktrees while agents run, pausing the repo's `--docker` sessions for its Git calls; plain `git worktree add` and `remove` work too, while no `--docker` session runs in the repo:

```sh
pen worktree add ../myrepo-feature -b feature
cd ../myrepo-feature
pen claude
# after exiting this worktree's agent and saving any work you need:
cd ../myrepo
pen worktree remove ../myrepo-feature
```

Run `pen worktree list` to see each checkout's branch and whether a session runs there. Worktrees share Git data, agent logins and home caches. Each has its own project settings and Docker-in-Docker data, with matching project approvals carried over automatically.

Put worktrees beside the repo. Removing a worktree deletes its checkout, including ignored files, along with its Docker data and approvals. The branch stays. Pen refuses removal while a session runs in that worktree. While a `--docker` session runs in the repo, keep other host Git commands for after it ends.

See [Worktrees](worktrees.md) for command options, what is shared, checkout differences and recovery.

### Submodules

Initialize submodules on the host with `git submodule update --init --recursive` before starting Pen. Agents can work and commit inside an initialized submodule, but can't create, change, move or remove anything named `.git` in it, or move it or a directory above it. Pen makes the directory of a submodule that isn't checked out, and refuses one whose checkout is a symlink or a file, and a repo with more than 100 submodules. If Pen refuses a submodule with its own `.git` directory, run `git submodule absorbgitdirs` on the host. Pen supplies only the selected GitHub owner's token, so private submodules under another owner need their own access.

Host Git that removes or replaces a submodule's checkout while a session runs, such as `git submodule deinit` or `update`, or switching to a branch without the submodule, can take that protection away. Pen's proxy notices within about a second, even while something in the sandbox still uses the old directory, such as a shell whose working directory is in it. [Pen pauses the agent](#when-pen-pauses-the-agent) while the proxy restarts and protects whatever is at the checkout's path again, usually within a second or two, or once the directory is back if the host removed it. In the moment before the pause the agent can reach that directory directly. Pen moves aside a `.git` the agent puts or changes there, but host Git run in that moment could still find it. Host Git that moves a submodule's checkout, such as `git mv`, takes nothing away from the checkout, whose protection moves with it, and the old path is no longer a submodule's, so Pen covers it as it does the rest of the project, by moving aside a `.git` the agent puts there. Restarts in quick succession take longer each time. Keep host Git that removes or replaces submodules' checkouts for after the session where you can.

### Repos cloned inside the project

Pen can start in a repo with other repos cloned inside it, such as `vendor/lib`, or in a plain folder of clones, such as a workspace holding a few dozen repos with symlinks into one of them. The proxy serves each clone's `.git` as it serves the project's own, so agents can work and commit in each clone, but can't change the config or hooks in its `.git`, move or remove its `.git`, or move the clone or a directory above it. Pen serves up to 100 of these together: the project's `.git`, its submodules' checkouts and the clones' `.git` directories.

Pen serves only plain clones: a `.git` directory, outside every submodule's checkout, with no submodules of its own, and passing the checks the project's own `.git` gets. A file a clone's config includes from its working tree, such as `include.path = ../.gitconfig-shared`, is refused, as the project's own includes are, by a session without `--docker`, and mounted read-only and restored at its end by a `--docker` session, and Pen refuses the includes it can't protect in the same way (see [protected files](git-safety.md#protected-files-and-quarantine)). In a `--docker` session the mount doesn't stop the agent replacing such a file in a directory below the project directory: it can rename that directory and put another file at the included path. On a filesystem that ignores case, Pen warns that the agent could also change one by writing another case of its name. It also refuses a clone's include of a file in any clone's `.git`, which the proxy serves. Pen warns about a clone's `core.hooksPath` inside the project, as it does about the project's own. It refuses to start, naming each, with:

- a clone with submodules of its own, or one of its linked worktrees inside it: run Pen in that clone instead;
- a repo inside a submodule's checkout, or a submodule with its own `.git` directory: run `git submodule absorbgitdirs` on the host for the latter;
- a `.git` symlink, a `.git` file that isn't one of the project's own worktrees or submodules or a [linked worktree of a repo outside the project](#linked-worktrees-of-repos-outside-the-project), or a bare repo;
- a clone whose `.git` has a `commondir`, a repo inside it, a split or sparse index, or a `config`, `config.worktree`, `hooks`, `worktrees` directory or worktree entry that's a symlink;
- a clone on a filesystem that doesn't record when a directory was made (most do), since Pen pins each clone's `.git` by its device, inode and creation time to tell it from another made in its place, or on an overlay file system, where that time changes (see [platforms](#platforms)).

With [Docker-in-Docker](#docker-in-docker), the daemon's containers find each clone's `.git` served the same way, with the gaps that section lists, and the session-end check checks each clone's `.git` as it does the project's own, restoring its `config` and moving aside its hooks that are new or changed.

A repo cloned while a session runs, including by the agent's own `git clone`, isn't served: Pen moves its `.git` aside, as it does any `.git` the agent makes. So does host Git that removes and clones a served repo again while a session runs: Pen moves the new clone's `.git` aside and never serves it, since the agent could have reached it before Pen noticed, and [pauses the agent](#when-pen-pauses-the-agent) while its proxy restarts. That holds even when the filesystem gives the new `.git` the removed one's inode, as ext4 does: Pen pins each served `.git` by its creation time too, and refuses to start where the proxy's container can't tell it, but on macOS, whose own filesystems (APFS and HFS+) never reuse an inode number. A project on another filesystem there, such as exFAT or a network share, can reuse one: a served repo you remove and clone again while a session runs may then be left where the agent can write its `.git`, unguarded, until the session's end moves it aside (where the filesystem records creation times). Clone, remove or re-clone nested repos between sessions.

`pen sign`, and `pen worktree remove` while `--docker` sessions run, leave in place the clones a session would serve. A clone a session wouldn't serve as it is now, because a `.gitmodules` entry or gitlink names it, say, which the agent can write, stays where it is too, but they refuse until you've looked at it: start a session to see why it isn't served, then fix it or move it yourself.

### Linked worktrees of repos outside the project

Pen can start in a linked worktree, and in a plain folder of linked worktrees of repos outside it, such as a workspace a script makes for an issue with `git worktree add` in a few dozen repos. Each worktree's `.git` file may point at its entry in the repo's `.git/worktrees/` directly, or through one symlink in a directory outside the project, as such scripts do to keep the path stable. The proxy serves each repo's `.git` at its own path, so agents can work and commit in each worktree: branches, tags, objects, and the worktree's own `HEAD`, index, stash, rebase and bisect state. They can't change the repo's config or hooks, the main checkout's `HEAD`, index or other state, other worktrees' entries, the worktree's `.git` file or what ties its entry to it (`commondir`, `gitdir`, `locked`, `config.worktree`), or add, lock, move, repair, remove or prune worktrees. The agent finds the symlinks a `.git` file goes through as read-only copies Pen makes, never the directory on the host. Pen warns about a repo's `core.hooksPath` inside one of its worktrees, as it does about the project's own, and treats the files a repo's config includes from the project as it does a clone's. Pen serves up to 100 git dirs and submodule checkouts together, counting each repo once however many of its worktrees are in the folder.

The refs an agent can move include each repo's shared branches and remote-tracking refs, and its `rr-cache` (the conflict resolutions `git rerere` reuses) is shared too. A branch or ref you check out on the host, such as a script checking out `origin/<default>` in each repo, may have been moved by an agent, so review what it points at as you would any agent's work.

Host Git can add and remove worktrees of those repos while sessions run, as such scripts do, and sessions in the repos and in their worktrees can run at once. A worktree added inside the folder while a session without `--docker` runs there stays if it's of a repo the session serves, through the same directory of symlinks or none; the session's agent can't use it until the next session. A `--docker` session moves aside the `.git` file of any worktree added inside the folder during it, live or at its end, since containers in its daemon could forge one: add worktrees there between `--docker` sessions. A worktree removed on the host while a session serves it is gone for the agent's Git too. See [limitations](limitations.md#git-during-and-after-a-session) for worktrees added during a session and other gaps.

Pen refuses to start in a folder with a worktree whose `.git` file goes through a symlink inside the project, more than one symlink, a `.` or `..` after another name in its path or the symlink's target, or one in a directory that holds the project; a worktree of a bare repo; one with submodules, unless the project is that worktree; a repo whose `.git` is under a directory the sandbox has of its own, such as `/tmp` or `/var/tmp` on Linux; and, as for clones, a repo whose `.git` has a `commondir` or a repo inside it, or is on a filesystem that doesn't record when a directory was made or on an overlay file system (see [platforms](#platforms)).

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

The daemon gets its own proxy, proxy-dind, which serves the repo to it as the session's proxy serves it to the agent: the project's `.git`, its submodules' checkouts, the `.git` of each [repo cloned inside it](#repos-cloned-inside-the-project), and the repos of [linked worktrees](#linked-worktrees-of-repos-outside-the-project) outside it, each at its own path. A container the agent starts with the project bound in the usual way (`docker run -v "$PWD:$PWD"`, a Compose bind) finds Git working there with the agent's refusals, or, while proxy-dind is down, errors or no repo, never the real one. In a [folder of linked worktrees](#linked-worktrees-of-repos-outside-the-project), that bind alone isn't enough: each worktree's `.git` file leads outside the project, to its repo and any directory of symlinks on the way, so Git in the container says `fatal: gitfile does not point to a valid repository` unless the container also binds those directories at the same paths, which it gets read-only. A linked worktree's repo outside the project is never in the daemon at all, only proxy-dind's filter at its path, read-only: the daemon's containers can run `git status` or `git log` in those worktrees, but not commit, fetch or update the index there, which the agent's own Git can. Pen starts the daemon and proxy-dind before the agent, so a `--docker` session in a repo takes a few seconds longer to start, and pauses the agent and the daemon whenever proxy-dind isn't ready, as for the session's proxy.

The daemon's containers can still reach the project's real git directories, unlike the agent: through a bind that leaves out what's mounted inside the project (`--mount type=bind,...,bind-recursive=disabled`, or a `local` volume of type `none` with the `bind` option), or by undoing mounts from a privileged container, which can write the repos of linked worktrees outside the project too. So a `--docker` session, unlike any other, keeps the [session-end Git check](git-safety.md#at-session-end), for the project's own `.git` and each clone's, moving aside the hooks there that are new or changed, and checks the repos of linked worktrees outside the project for new hooks and settings that run programs, naming each repo it finds them in. It saves the files it protects when it starts, and `pen worktree add` and `remove` pause it. Keep host Git out of the project and its clones until it ends, and in a folder of linked worktrees, out of those worktrees' repos outside the project and all their other worktrees too. See [Docker-in-Docker limitations](limitations.md#docker-in-docker-and-the-git-protections).

The main checkout and each linked worktree can run one `--docker` session at a time. To work beside a running `--docker` session, open a shell in it with [`pen attach`](#attaching-to-a-running-session), which shares its daemon, or start the second session in a [linked worktree](worktrees.md). Each checkout keeps its images and other daemon data in its own Docker volume, so disk use grows with each checkout that uses `--docker`. Moving a worktree or deleting it with plain Git leaves its volume behind. Use `pen worktree remove` to remove both, even if the directory is already gone, or `pen clean` to reset the home and all of the repo's Docker data.

Pen sets `DOCKER_HOST` and configures the Docker client so child containers and builds use the session proxy. You can use `docker` normally. If a script passes `-H`, use the exact value of `$DOCKER_HOST` (`tcp://dind-<hash>:2375`). Hard-coding `tcp://dind:2375` misses the proxy configuration. Published ports are reachable at `dind:<port>` inside the sandbox.

- Bind-mount sources resolve inside the daemon, not the sandbox. Only the project, `/tmp` and `/var/tmp` exist at the same paths in both, as the colon-separated `$PEN_DOCKER_SHARED` lists. So `docker run -v "$(mktemp -d):/x"` and test fixtures under `$TMPDIR` work, unless `[env]` points `TMPDIR` elsewhere. Copy anything else under one of the shared paths before mounting it, and don't bind-mount from `~`.
- The shared temp directories are in memory. The agent and the containers that mount them share 4 GB for `/tmp` and 1 GB for `/var/tmp`.
- Add service names to `NO_PROXY` when containers need to talk to each other.
- On rootful Linux, pass `--user` when child containers need to write to the checkout as you.
- Except under rootless Docker, also pass `--user` when child containers write under `/tmp` or `/var/tmp`. The agent can't remove or replace what a root container leaves there, except directly inside a directory the agent created.

## Pen's proxy

Each session runs Pen's proxy in a container of its own beside the agent's, named after the session with `-proxy` at the end. It runs `pen-proxy`, which:

- **Carries the agent's network traffic.** It's the agent's only route out, and lets through only the domains you allow (see [network](network.md)).
- **Serves the repo's git dirs** through its git filter, a FUSE file system it mounts over each in the agent's container: the project's `.git`, its submodules' checkouts, the `.git` of each [repo cloned inside the project](#repos-cloned-inside-the-project) and the repos of [linked worktrees](#linked-worktrees-of-repos-outside-the-project) outside it. The agent's Git works as usual, but the filter refuses, as they're made, the writes that would make host Git run the agent's code. Where the filter isn't mounted, the agent finds an empty read-only directory, which Git takes for no repo, never the real one.
- **Watches the project** and moves aside a `.git` the agent makes, within moments.
- **Answers Pen** over a control channel Pen reaches through Docker, for live [`pen allow` and `pen deny`](network.md) updates and the checks that [pause the agent](#when-pen-pauses-the-agent) while the proxy isn't ready.

The proxy shares the agent's process namespace, so the agent can see its processes and signal them (see [when the proxy stops](limitations.md#when-the-proxy-stops)), and it ends with the agent's container. In a project with no repo it runs no git filter. In a `--docker` session whose proxy runs the git filter, a second one, proxy-dind, runs in the process namespace of the session's Docker daemon, with the git filter and the control channel alone and no network, to [serve the same repos to the daemon's containers](#docker-in-docker).

### The proxy's privileges

Mounting the filter in the agent's container takes privileges that nothing else in the proxy needs, so the proxy starts with them and drops them before it serves anything:

- The container starts as root with every capability dropped except the five its start script uses: `SETUID`, `SETGID` and `SETPCAP` to become your user, and `SYS_ADMIN` and `SYS_CHROOT` to mount the filter. It also gets `/dev/fuse`, a read-only root file system and `no-new-privileges`.
- The start script mounts the filter through `pen-mount`, a small static helper that enters the agent's mount namespace (or the daemon's, for proxy-dind) as an unprivileged user and mounts only over the directories Pen planned, refusing a path with a symlink on the way or a directory that isn't the one the proxy serves. The script then becomes your user, with no capabilities, no supplementary groups and no way to gain privileges, and starts `pen-proxy`. A restarted proxy does the same again. Under rootless Docker, the processes Pen starts in the container to reach the control channel run as root there, and drop every capability the same way before they connect.
- The proxy runs without an AppArmor profile, because Docker's default profile refuses the FUSE mount on hosts that use AppArmor, such as Ubuntu and Debian. The agent's container keeps Docker's default profile.
- Every program in the image is executable but not readable, which keeps the agent, even running as the same user, from tracing them or reading their memory, environment or files through `/proc`. That needs the kernel setting `fs.suid_dumpable` at 0 or 2: the proxy [refuses to start](troubleshooting.md#linux-the-proxy-reports-fssuid_dumpable-is-1-on-the-host) otherwise.

The proxy binds the project read-write, as the agent's container does, and the repos of linked worktrees outside the project, so that its filter and watcher can act on them. proxy-dind binds the same directories, and those outside the project read-only.

### The proxy's image

A release of Pen names the image it runs by digest, `ghcr.io/mmonteleone/pen-proxy@sha256:…`, which the same release builds for `linux/amd64` and `linux/arm64` and publishes with a build provenance attestation (see [Releasing](../CONTRIBUTING.md#releasing) for how to verify it). The release notes name the digest. When Docker doesn't have the image, the next session or `pen upgrade` pulls it, saying `pulling Pen's proxy image …`. A Pen built from source runs the image `cli/install.sh` built for it, which it never pulls.

Only Pen's build chooses the image, or `PEN_PROXY_IMAGE` in the environment you start `pen` in, never `.pen/` or your user config. See [troubleshooting](troubleshooting.md#pen-cant-get-its-proxy-image) if Pen can't get it.

### Offline use

A session needs its images in Docker before it starts: Pen's base image, the tools image for the tools you select, the project layer from a `.pen/Dockerfile`, the proxy image and, with `--docker`, the Docker-in-Docker image. Pen builds or pulls each the first time it's needed, which takes the network. To work offline, start a session with the same tools (and `--docker`, if you use it) while you're online, after installing or updating Pen. `docker image prune -a` removes images no container is using, the proxy image among them, so avoid it before going offline.

### Platforms

Pen is tested on macOS with OrbStack, and on Linux with rootful and with rootless Docker. Its integration suite has also been run on Docker Desktop for Mac. On both macOS engines, a rename on the host above a repo a session serves [can briefly expose its git dir](limitations.md#git-during-and-after-a-session) to the agent. Other runtimes haven't been tested. Each needs, on the machine or VM that runs Docker:

- Linux 5.6 or later, with FUSE (`/dev/fuse`), which the git filter's mount needs.
- `fs.suid_dumpable` at 0 or 2, as [above](#the-proxys-privileges).
- Under rootless Docker, cgroup v2: without it Docker can't pause containers, and Pen ends a session the first time it would [pause the agent](#when-pen-pauses-the-agent), usually as it starts, while the proxy scans the project.
- Enough inotify instances and watches for the proxy to watch the whole project, as [pausing the agent](#when-pen-pauses-the-agent) describes.

Pen has been tested with projects on APFS (through OrbStack's file sharing) and on Linux disk file systems such as ext4. Docker's storage driver doesn't matter, since both containers bind the project from the host. Repos [cloned inside the project](#repos-cloned-inside-the-project) and [linked worktrees' repos outside it](#linked-worktrees-of-repos-outside-the-project) need a file system that records when a directory was made, as those sections say. They can't be on an overlay file system, as when the machine's root is one: copying a directory up from a lower layer gives it a new creation time, so Pen could no longer tell the repo's `.git` from another made in its place. Pen refuses to start with such a repo, and with one where it can't tell whether the file system is an overlay, and `pen sign`, and `pen worktree remove` while `--docker` sessions run, refuse while a clone like that is in the directory they check, leaving it where it is. The project's own `.git` isn't affected. The project folder can be on an overlay file system: as a session starts, Pen copies the folder up from a lower layer if it's still there, by setting its timestamps to the ones it has, so that its creation time stays as it is and the session's end can tell it from another folder put in its place. Pen refuses to start if it can't copy the folder up, such as when it isn't yours or the upper layer is read-only, or if it can't tell whether the file system is an overlay.

## Differences from running on the host

- Pasting images into the sandboxed agent is unsupported. Save images in the project and give the agent their paths.
- The sandbox's terminal is `TERM=xterm`. Pen passes your `COLORTERM` through, so agents still use your terminal's full color range. Set `COLORTERM` under `[env]` to override it.
- Forward ports to reach sandbox servers from your browser. See [dev servers](#dev-servers).
- The proxy carries HTTPS to port 443 and plain HTTP to port 80 only. GitHub SSH remotes are rewritten to HTTPS.
- Use current time zone names such as `America/Los_Angeles`. To use a legacy name such as `US/Pacific`, select the [.NET tool](tools.md#net), which includes `tzdata-legacy`, or install that package in a [project Dockerfile](configuration.md#extra-software-with-a-dockerfile).
