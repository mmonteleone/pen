# Troubleshooting

Common problems, grouped by when they show up, with the fix and a link to the details. Pen's own messages start with `pen:`, and many end with a `hint:` line naming the command to run next.

- [Starting a session](#starting-a-session)
- [During a session](#during-a-session)
- [Docker-in-Docker](#docker-in-docker)
- [After a session](#after-a-session)

## Starting a session

### Pen refuses to run in this directory

Pen runs from the root of a project or repo. It refuses a subdirectory of a Git repo (`… is inside the git repo at …: run pen from the repo root`), your home directory, and directories that overlap Pen's own config, state or cache. `cd` to the repo root and try again.

It also refuses a project with a repo it can't serve, naming it and why, such as a repo cloned inside the project, or a linked worktree's repo outside it, on an overlay file system. See [repos cloned inside the project](sessions.md#repos-cloned-inside-the-project) and [platforms](sessions.md#platforms).

On an overlay file system, Pen refuses to start if it can't copy the project folder up from a lower layer (`… is on an overlay file system and pen couldn't copy it up …`), since it couldn't tell at the session's end whether the folder was replaced. Copying up needs permission to change the folder's timestamps, so check that the folder is yours and that the overlay's upper layer is writable. See [platforms](sessions.md#platforms).

### Pen asks to approve project settings, or won't start without a terminal

The project's `.pen/` asks for something that expands access, such as new domains, tools, `docker = true` or a Dockerfile. Run `pen trust --list` to see what, then `pen trust` to review and approve it. Without a terminal, a session starts only when existing approvals cover every request. See [approving project settings](configuration.md#approving-project-settings).

### The first start is slow

The first session builds the base image and installs the agent and any tools, which can take a few minutes. Later sessions reuse the images. A new tool combination or a `pen upgrade` builds again.

### A port is already in use

An explicit `--port` that's taken on the host fails, while a port from config is skipped with a warning. Another Pen session may hold it: `pen ps` lists each session's ports. See [dev servers](sessions.md#dev-servers).

### Pen refuses because of a session that's still open

Messages that name an open or unfinished session usually mean an earlier session ended badly. Exit the session named, or run `pen true` in the project if its Pen was killed. See [after a session](#after-a-session).

### Pen hasn't finished checking for repos a sandbox made

A session without `--docker` ends by checking the project's working tree for repos its sandbox made, and a `--docker` session by checking its Git (see [at session end](git-safety.md#at-session-end)). Until that check finishes, Pen doesn't start a session in the project, or in a folder that holds it or lies inside it.

- **`pen is still checking the working tree at the end of session …`** or **`pen is still checking Git at the end of session …`:** another Pen is ending that session now. Wait for it to finish, then try again. If its check couldn't finish, `pen ps` warns of the session.
- **`pen couldn't check all of the project …`** or **`pen couldn't finish checking the project's Git after an earlier session`:** the warning above it names what stopped the check. Fix that, then try again.
- **`pen hasn't finished checking a directory that holds this project or is inside it …`:** a session of another project, named with the directory it started in, hasn't finished its check. Run `pen true` in that directory, which checks again and says what it can't check, then try again. If that folder was moved or deleted, the refusal says how to end a session whose check is pending, and `pen clean --stale` lists the session under `kept, sessions that haven't ended:` and says how to end it.

### Pen can't get its proxy image

Each session runs Pen's proxy image, which Pen pulls when Docker doesn't have it (`pulling Pen's proxy image …`). If the pull fails, Pen stops with `docker pull … failed: …`: check that Docker can reach `ghcr.io`, or that `PEN_PROXY_IMAGE`, if you set it, names an image Docker can pull. A Pen built from source runs the image `cli/install.sh` built for it, and says `Pen's proxy image … isn't here, and it's built locally` once Docker no longer has it, for example after `docker image prune -a`. Run `cli/install.sh` again, or set `PEN_PROXY_IMAGE` to a published image.

### Pen says it couldn't start the session's proxy

`couldn't start the session's proxy, so the session is ending: …` means Docker couldn't create or start the proxy's container. The rest of the message is Docker's reason. Check that Docker is running and has room, then start the session again. A reason that names `/dev/fuse` means the machine that runs Docker has no FUSE: on Linux, load it with `sudo modprobe fuse`. See [platforms](sessions.md#platforms).

### The session ends because its proxy didn't start

`pen-entrypoint: the session's proxy didn't start within 60 seconds, so the session can't reach the network: ending it` means the proxy's container started but the proxy didn't accept connections in time. Pen prints what the proxy logged under `the session's proxy reported:`. Lines starting `pen-proxy start:` say why it refused to start, as in the next entry, and lines starting `pen-mount:` why it couldn't mount its git filter, such as a kernel older than Linux 5.6.

### The session ends because its proxy didn't mount its git filter

`the session's proxy didn't mount its git filter at <path> within 60 seconds, so git can't be used there: ending it` means the proxy ran but couldn't mount its git filter over a repo's `.git`. Pen prints what the proxy logged under `the session's proxy reported:`, and lines starting `pen-mount:` say why, such as a kernel older than Linux 5.6. See [platforms](sessions.md#platforms).

### The session ends because Pen couldn't pause the agent

`couldn't pause the agent while the session's proxy isn't ready, so the session is ending: …` means Docker failed to pause the agent's container while the proxy was starting or catching up. Under rootless Docker this happens when Docker has no cgroup v2, which pausing needs. See [platforms](sessions.md#platforms).

### Linux: the proxy reports `fs.suid_dumpable is 1 on the host`

The proxy refuses to start when the kernel setting `fs.suid_dumpable` is 1, since its processes would then stay readable by the agent: `pen-proxy start: fs.suid_dumpable is 1 on the host; it must be 0 or 2`. Run `sudo sysctl fs.suid_dumpable=0` (or `2`), and set it in `/etc/sysctl.d/` to keep it after a reboot.

## During a session

### A download or API call fails

The proxy probably blocked it. On the host, in the same project directory, run `pen allow` to see what was blocked in the last 7 days, then `pen allow <domain>` and retry. A domain that's allowed but still fails may be covered by a `deny` rule (`pen deny` lists them), be a raw IP address, or resolve to a private address in [open egress](network.md#open-egress). Only HTTPS to port 443 and plain HTTP to port 80 go through the proxy, so other ports and protocols, including SSH, don't work. See [network](network.md).

### `pen allow` says the session's proxy has stopped

The session has no network: its proxy stopped and nothing restarted it. Docker restarts it only when it exits with an error, and the session's own Pen restarts it otherwise, so this happens when the session's Pen was killed and the proxy was stopped or killed with `docker stop` or `docker kill`, or was removed. End the session and start another. See [if the proxy stops](network.md#if-the-proxy-stops).

### Git in the sandbox says `Permission denied` or `Stale file handle`

`Permission denied` from the agent's Git, for a file in `.git`, means Pen's proxy refused a write that could make host Git run the agent's code, such as a change to config or hooks or a `git rebase --exec`. Make such changes on the host. `Stale file handle` means host Git replaced a file in `.git` just as the agent's Git read it: run the command again. See [Git in the sandbox](sessions.md#git-in-the-sandbox).

### The agent stops responding for a moment

Pen pauses the agent while the session's proxy isn't ready, and says why, except for a pause shorter than about 3 seconds while the proxy starts, catches up with changes (as after a large `npm install`), or mounts a directory again after host Git replaced it. See [when Pen pauses the agent](sessions.md#when-pen-pauses-the-agent).

### The agent asks me to log in in every repo

Logins live in each repo's sandbox home, so each repo needs its own. To skip that, put a token under `[env]` in your user config, such as `CLAUDE_CODE_OAUTH_TOKEN` from `claude setup-token`. See [logins and API keys](configuration.md#logins-and-api-keys).

### Git or `gh` can't reach a private repo

Add a fine-grained GitHub token for the repo's owner under `[github]` in your user config. Pen passes only the token for the owner of `origin`, or for `github_owner` in project config. SSH remotes are rewritten to HTTPS inside the sandbox, so they use the token too. See [GitHub](configuration.md#github).

### I can't reach the dev server from the host

Start the session with `--port <n>`, or set `ports` in `.pen/config.toml`, and make the server listen on `0.0.0.0` rather than `localhost`. See [dev servers](sessions.md#dev-servers).

### `npm install -g`, `pip install` or `go install` doesn't work as expected

The image's Node and system Python are read-only during a session. Use `npx` or project dependencies for Node, and `uv sync` or a virtual environment for Python. `go install` and `cargo install` put commands in `~/go/bin` and `~/.cargo/bin`, which aren't on `PATH`. See [Node and Python](tools.md#node-and-python).

### A toolchain or system package is missing

Add a toolchain with `--tool` or `tools` in config (`pen tools` lists them). For other software, add a [project Dockerfile](configuration.md#extra-software-with-a-dockerfile).

### `pen attach` finds no session

It looks for a session started in the current directory or one it's in. Run `pen ps` for session IDs, then `pen attach --session <id>` from anywhere. A session whose agent has exited takes no new attaches. See [which session](sessions.md#which-session).

### A hidden file is still visible

Hide rules are matched when the session starts, so files created later aren't hidden. On macOS's default case-insensitive filesystem, another spelling of the name can reach the real file. Hiding a directory is sturdier. With `--docker`, hiding isn't enforced at all. See [hidden and replaced files](limitations.md#hidden-and-replaced-files).

### A pasted image doesn't reach the agent

Pasting images into the sandboxed agent isn't supported. Save the image in the project and give the agent its path.

### The terminal is garbled after the agent exits

An agent can leave the terminal in a mode such as the alternate screen, which can also hide the warnings Pen printed after it. Run `reset`.

## Docker-in-Docker

### A bind mount is empty, or `not a directory`

Bind-mount sources resolve inside the session's Docker daemon, which shares only the project, `/tmp` and `/var/tmp` with the sandbox. Copy the files under one of those first, and keep `TMPDIR` at its default. See [Docker-in-Docker](sessions.md#docker-in-docker).

### Containers started by the agent can't reach the network or each other

Pen configures the Docker client so containers and builds use the session proxy, so the domains they need must be allowed. A script that passes `-H` must use `$DOCKER_HOST` exactly. Add service names to `NO_PROXY` when containers talk to each other.

### A second `--docker` session is refused

Each checkout runs one `--docker` session at a time. Open another shell in the running one with `pen attach`, or start the second session in a [linked worktree](worktrees.md).

## After a session

### Pen was killed, or its terminal or pane closed

Run `pen true` in the project. It finishes the cleanup the killed Pen didn't, and its Git check (for a session without `--docker`, the move of repos the agent made in the working tree): do that before any host Git, then look for `….pen-quarantine` files in the project and its Git directory, since Pen doesn't repeat quarantine notices. If shells are still attached to the session, exit them first: the last one to exit ends the session. See [how the session ends](sessions.md#how-the-session-ends).

### Pen printed "git wasn't checked: don't run git here"

A `--docker` session's Git check couldn't finish. Inspect the repo by hand before using Git on the host. Starting another session doesn't mean it's safe. See [when a check or restore fails](git-safety.md#when-a-check-or-restore-fails).

### Pen printed a recovery command

Run it exactly as printed, on one line. Running parts of it separately could let a Git-aware shell prompt run planted code. Keep the session files until it succeeds, because they may hold the only good copies of protected Git files.

### `….pen-quarantine` files appeared

At a `--docker` session's end, Pen moved aside files that could make host Git run code, such as a changed `.git/config`, a nested repo or a new `config.worktree`. The proxy also moves aside a `.git` an agent makes in any session, as `.git.pen-quarantine-…`, and renames the `HEAD` of a directory laid out as a bare repo, and every session's end moves aside a repo in the working tree it didn't start with, as `….pen-quarantine`. Read them before deciding whether to put anything back. See [protected files and quarantine](git-safety.md#protected-files-and-quarantine).

### Sessions show `(paused)` in `pen ps`

A session's own Pen pauses its agent while the session's proxy isn't ready, and unpauses it once it is. See [when Pen pauses the agent](sessions.md#when-pen-pauses-the-agent). If that Pen was killed meanwhile, nothing unpauses it: end the session with `docker rm -f` and the name of its agent's container, which `docker ps` lists.

Otherwise a `pen worktree add` or `remove` was interrupted while it had the repo's `--docker` sessions paused. The next session, `pen sign`, `pen clean`, `pen allow` or `pen deny` in the repo unpauses them. See [pausing and recovery](worktrees.md#pausing-and-recovery).

### Sessions show `(pen exited)` in `pen ps`

The session's Pen exited without ending it: it was killed, or the session's end couldn't finish, as when removing its containers failed. Nothing checks its proxy then, and its containers may still be running until a Pen command in its project ends the session. With shells attached, the last `pen attach` to exit ends it. Otherwise run `pen true` in the directory the warning names. If that directory is gone, `pen clean --stale` lists how to end the session.

### `pen sign` or `pen clean` refuses

Both wait for sessions to end. `pen sign` refuses while a session runs in its own checkout or a folder holding it, and `pen clean` while one runs anywhere in the repo, including sessions kept open by attached shells. A session in another project that serves the repo, in a folder of clones that holds it or of linked worktrees that holds one of its worktrees, also blocks them: `pen clean` refuses while one serves any of the repo's dirs, and `pen sign` while one serves the checkout it runs in (`pen worktree remove` of a served worktree refuses too). They refuse for such a session whose Pen was killed too, until a Pen command in its project ends it. A `--docker` session kept open for its protected copies, because its project folder is gone or was replaced, makes `pen clean` refuse in a project it holds or serves as well, until you end it with `rm -r` of its directory, as its advice says. Exit those still running, and end each of the others as its line in the refusal says: for one whose Pen was killed, which `pen ps` marks `(pen exited)`, that's `pen true` in its project, or `pen clean --stale` where its directory is gone.

### A session won't start because of a repo it would serve

A session in a folder of clones or of linked worktrees takes the locks of each repo it serves, as a session started in that repo would. It refuses to start while `pen sign` runs in one of them (`a pen sign is running in <dir>, which this session would serve`), `pen worktree remove` removes one, or `pen clean` runs in one's repo. A `--docker` session also waits, saying so, while `pen worktree add` or `remove` runs in one of those repos, and refuses if it's still running after 10 minutes. Let the command finish, then start the session again.
