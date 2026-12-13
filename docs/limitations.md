# Limitations

Pen limits an agent's access to your machine and network. It doesn't make the agent's work safe to run, prevent it from destroying the mounted project, or protect against a deliberate container escape. Use a VM if you need a separate kernel.

## Before you start

- **Keep backups.** The checkout is mounted read-write. An agent can delete files, uncommitted work and unpushed commits.
- **Keep host Git out of the repo until every `--docker` session ends**, including linked worktrees, IDE Git integrations and Git-aware shell prompts. Without `--docker`, host Git can run beside the agent, but for [a moment after the agent makes a repo](#git-during-and-after-a-session).
- **Give the sandbox only the credentials it needs.** Tokens and logins retain their usual permissions. Allowed domains can receive uploads.
- **Use file hiding with care.** It has filesystem gaps and doesn't remove secrets from Git history.
- **Enable Docker-in-Docker only when needed.** Containers its privileged daemon runs can get past Git and file-hiding protections.
- **Review changes before using host tools.** Build scripts, agent settings and editor config can run commands with your host credentials. Include ignored files in that review.
- **Treat the sandbox home as untrusted.** It's a host directory the agent writes. Keep host Git, IDEs and Git-aware shell prompts out of it.

See [configuration](configuration.md) for the settings mentioned here. The boundaries below apply even when a session finishes without warnings.

- [Git during and after a session](#git-during-and-after-a-session) and [when the proxy stops](#when-the-proxy-stops)
- [Project files host tools act on](#project-files-host-tools-act-on)
- [The sandbox home](#the-sandbox-home)
- [Shared caches](#shared-caches)
- [Network and credentials](#network-and-credentials)
- [Hidden and replaced files](#hidden-and-replaced-files)
- [Docker-in-Docker](#docker-in-docker-and-the-git-protections)
- [Attached shells](#attached-shells)
- [Terminal output](#terminal-output)

## Git during and after a session

An agent that could write `.git` could create files that redirect host Git to config or hooks it controls, and then even `git status`, an IDE scan or a shell prompt would run code on the host. Pen's proxy refuses those writes as they're made, so host Git can run in the repo while sessions without `--docker` run, with these gaps:

- **A moment after the agent makes a repo.** The proxy moves a `.git` the agent makes aside, and renames the `HEAD` of a directory it lays out as a bare repo, within moments, not at once, and only while it runs (see [when the proxy stops](#when-the-proxy-stops)). Host Git run in that moment, in or below that directory, could use the agent's repo. The session's end moves aside what the proxy missed. Set `safe.bareRepository = explicit`.
- **Docker-in-Docker.** Containers in a `--docker` session's daemon can write the repo's git dirs past the proxy. Treat `.git` as untrusted until every `--docker` session in the repo has ended, as [Docker-in-Docker](#docker-in-docker-and-the-git-protections) explains.
- **Attached shells keep a session running** until they exit, even after its agent exits or its Pen is killed, and its container can still write the repo. See [how such a session ends](sessions.md#how-the-session-ends).
- **Objects aren't verified.** The proxy keeps the loose objects a repo has when the session starts from changing: the agent can't write or truncate one, rename another file onto it, or remove it and make it again while the proxy runs. It doesn't check objects, though. A new pack, a pack removed with a loose copy of an object put in its place, a split commit-graph, a multi-pack index or bitmap, or a new loose object whose content doesn't match its name can change what a commit checks out or what `git add` records. `git fsck` reports them. The agent can also delete branches, tags and other refs, and objects, as `git gc` does. Review its commits before you sign or push.
- **The proxy keeps the permissions it gives itself.** To look into a directory and move aside a `.git` the agent makes there, the proxy adds owner read and search permission to directories in the project that lack them, and owner write to the directory it moves the `.git` in, and doesn't take them away again. The agent runs as the same user and could make the same changes. The end of a session does the same, and reports each change (see [at session end](git-safety.md#at-session-end)).
- **Start Pen through a consistent path.** Different paths to the same project, such as a macOS firmlink or Linux bind mount, can produce separate session locks and protection records. See [concurrent sessions and path aliases](git-safety.md#while-a-session-runs).

Pen disables hooks for its own Git calls, including [hooks named in config](git-safety.md#hooks-named-in-config), but your host Git still runs them, and those your own config names can run project files the agent changed. At session start, Pen warns about hooks stored in writable project directories, such as `.husky/`, including those of [repos cloned inside the project](sessions.md#repos-cloned-inside-the-project). Review those hooks before host use. Submodules can have writable hooks without a warning. A session without `--docker` refuses a config include of a file in the working tree, which it can't keep read-only. See [startup checks](git-safety.md#at-session-start).

In a [linked worktree](worktrees.md#sessions-in-a-linked-worktree), the agent can change only what all the repo's worktrees share (objects, branches and tags) and its own worktree's state. The main checkout's `HEAD`, index and other state, and other worktrees' entries, are read-only to it, so `git gc` there can't expire their reflogs, and may report errors for them. It can't add, lock, move, repair, remove or prune worktrees. A worktree added on the host while the session runs is read-only to it until the next session. In a [folder of linked worktrees](sessions.md#linked-worktrees-of-repos-outside-the-project), one added inside the folder during a session without `--docker` stays only if it's of a repo the session serves, with its `.git` file leading to its entry directly or through the directory of symlinks the session started with; Pen moves aside the `.git` file of any other, and of any worktree added during a `--docker` session, since containers in its daemon could forge one. Add such worktrees there between sessions, or run `git worktree repair <path>` from its main checkout after. The session's agent can't use a worktree added during it until the next session. Pen keeps each served worktree's `.git` file only while it holds what it held at the start: on a filesystem that ignores case, the agent can rewrite it through another case of its name, and Pen then moves it aside, so Git there finds no repo until you run `git worktree repair <path>` from the main checkout. Pen serves a linked worktree's repo only where none of the directories on its path is one the sandbox mounts, such as `/tmp` on Linux.

Repos cloned inside the project are served only as they were when the session started. The agent can't move or remove a clone, or a directory above one, while the session runs. Pen moves aside the `.git` of a repo cloned during the session, by the agent or on the host, and of a served repo the host removes and clones again, so Git there finds no repo, or the one around it, until you clone it again after the session. It renames the `HEAD` in a `.git` directory it moves aside too, so Git doesn't take what it moved for a repo, and the next session's start doesn't refuse it.

A session without `--docker` ends by removing its containers, then moving aside each repo in the project's working tree it didn't start with, which the proxy missed while it was stopped, and each made on the host while the session ran, which Pen can't tell apart (see [at session end](git-safety.md#at-session-end)). If it can't look everywhere, Pen checks again before the next session in the project, which it doesn't start until that check finishes, and doesn't start a session in a folder that holds the project or lies inside it either until then. It finds a folder holding the project even once it's renamed, by the folder its session pinned, but a folder inside the project only by the path its session started in, so it misses one renamed since, and it can't keep out a session there that starts before that end begins. There's nothing in `.git` to restore or move aside. At a `--docker` session's end, Pen stops the agent and its Docker-in-Docker daemon before restoring protected Git files and checking for known hazards. It moves suspicious files aside as `….pen-quarantine` and warns about paused Git operations. Read the warnings and review the agent's work before using host Git, even if the checks passed.

If Pen was killed, run `pen true` in the checkout to finish recovery. If it prints a recovery command after a `--docker` session, follow that advice and keep the session files: they may hold the only good copies of protected files. If Pen warns **"git wasn't checked: don't run git here"**, inspect the repo manually. Starting another session doesn't establish that it's safe.

A session in a folder of clones or of linked worktrees holds the locks of the repos it serves, so `pen sign` and `pen clean` in a served repo, and `pen worktree remove` of a served worktree, refuse while it runs; a `--docker` session also makes `pen worktree add` and `remove` in the repo refuse. A session whose Pen was killed holds no locks: `pen sign` and `pen clean` still refuse by finding it once, from the path it started in or the folder it pinned (and, for `pen clean`, the repo's Git directory it serves), and the worktree commands do for a `--docker` one. A killed session that still has shells attached isn't recovered. `pen true` says how many are attached and leaves it running, and `pen sign` in its checkout and `pen clean` refuse until they exit. For a `--docker` session, new `--docker` sessions, `pen sign` anywhere in the repo and the worktree commands refuse too. The last attached shell to exit ends the session and runs any checks.

On Docker Desktop for Mac and on OrbStack, renaming or moving a directory that holds a served `.git` (the folder of a nested clone, say) while a session runs can take the agent's mounts below it away, where Linux carries them along to the new path. In trials that happened in about half to two-thirds of renames, within tens of milliseconds. Inside the project, the agent can then reach the real `.git` at the new path until the proxy's watcher moves it aside, as it does any `.git` the session didn't start with, and could plant there what makes Git on this machine run a program, such as a hook or a `core.fsmonitor` setting, which goes aside with it. On Docker Desktop that window was measured at 150 to 310 milliseconds. On OrbStack the watcher moved the `.git` aside before the mounts went in every trial, but that's a race. Where the watcher can't move a `.git` aside, Pen pauses the agent at its next check and ends the session 10 seconds later, for its end check to try again. Renaming or moving the project dir itself, or a directory above it, takes the watcher's root with it, so the watcher moves nothing, and the agent may reach the real git dirs of every repo below it (its first write to a nested clone's `.git/config` came within tens of milliseconds of the rename, 23 to 60 milliseconds in trials). Pen notices at its next check, within about a second, pauses the agent and ends the session, on Linux too, where the mounts go along: Pen can't check a project it can't find. The session's end check can't check the moved project either, and says so: check the config and hooks of its git dirs (its own `.git`, and those of the repos nested in it and of its submodules) before running Git there. Git run in a renamed directory, by you, your shell prompt or your IDE, could run what was planted, so make such changes between sessions. Docker Desktop also puts a `deny delete` ACL (`ls -le` lists it) on each host directory where a running container has a bind or volume mounted inside another bind, and can leave it there once a directory above it is renamed. Pen binds nothing of the host's over a served `.git` or submodule checkout, so the host can remove or rename them while a session runs, but a session an older Pen started did: where that entry (`user:<you> deny delete`, exactly) stops a session's end check from moving a `.git` aside, the check removes it, says so, and moves the `.git`.

On the host, `git config --global safe.bareRepository explicit` and turning off VS Code's automatic repository detection reduce accidental exposure. They don't make host Git safe while a `--docker` session's containers can write to the repo. See [host precautions](git-safety.md#host-precautions).

See [Git precautions and recovery](git-safety.md) for what Pen checks, what it leaves in place, and how to handle failures.

## When the proxy stops

The agent runs as the same user as the session's proxy and can see its processes, so it can kill it, stop it, or use up the inotify instances its watcher needs. Then nothing moves aside a `.git` it makes until the proxy runs again, or Pen notices and [pauses the agent](sessions.md#when-pen-pauses-the-agent): within about 2 seconds for a proxy that doesn't answer (Pen checks once a second and gives the proxy a second to answer), and at the next check for one stopped and let go on again, which says it was held up. Host Git run meanwhile, in a directory where the agent just made a repo, could use it; the session's end moves aside any it left. A stop shorter than half a second goes unnoticed, holding the watcher up no longer than that. Until a new session's proxy first answers, Pen can't tell one that's stopped from one that's still starting, so a proxy stopped then may go unnoticed until about 15 seconds after Pen started it. Pen pauses the agent only while its own process runs: if the session's Pen is killed, nothing pauses it, though Docker still restarts a proxy that crashes or is killed. A process waiting on a stopped proxy's Git can't be paused, so Pen then restarts the proxy first, and ends the session if the agent still can't be paused. The proxy shares the user's uid because the files it creates in `.git` must be the user's on the host, and rootless Docker maps only root in a container to the user. That holds on every host: on rootful hosts with Docker's AppArmor profile `kill(2)` is refused, but a signal the agent has delivered through a file it owns isn't, so the outcome is the same.

The proxy's container, and a `--docker` session's proxy-dind, are limited to 1 GiB of memory, swap included where the host's kernel accounts for swap (where it doesn't, Docker can't limit swap, and the container can also use as much swap as the host allows). Where Docker can't set memory limits at all (rootless Docker without the memory controller delegated to your user, or rootless on cgroup v1), it drops the limit with a warning and the proxy can use more. Serving a folder of 69 repos on Linux, the proxy itself was measured at about 25 MiB resident when idle and, with light Git traffic, about 40 MiB of its own memory (47 MiB resident). It grows with the directories of the repos it serves and the size of the tree: caches of directory listings and the watcher's records aren't bounded across exports. Besides that it holds up to 64 MiB of buffers for Git's requests (96 MiB on a kernel with 64 KiB pages) and 64 MiB of copies of the index, refs and config Git replaces as it works (a larger index is read from disk as it is), however many repos it serves, and, in each repo where a rename is putting an index in place, the new index and the one it replaces, each up to 256 MiB: about 680 to 710 MiB in the typical worst case of these bounded parts, with one such repo's pair of indexes, within the 768 MiB `pen-proxy` keeps its heap to (three quarters of the limit), but not a ceiling for the proxy's total. Renaming large indexes into several repos at once can still make the proxy run short. `pen-proxy` fails a Git request that would take more with an I/O error, or fails itself where something else needs it, a stop. If the proxy reaches the limit all the same, the kernel kills `pen-proxy` and Docker restarts it: Pen pauses the agent meanwhile, as for any stop, says the proxy ran out of memory, and counts it towards the 3 stops that end the session.

The proxy's container starts with the privileges to mount its git filter in the agent's container, and runs `pen-proxy` without them. It runs without an AppArmor profile. See [the proxy's privileges](sessions.md#the-proxys-privileges).

## Project files host tools act on

The agent can edit project files that your host tools later act on. Pen doesn't check or protect these. Review build scripts, `package.json` scripts and `.envrc`, along with:

- **Claude settings:** `.claude/settings.json` and `.claude/settings.local.json` can set hooks, `env` and helpers such as `apiKeyHelper`. Host Claude Code uses them once you've trusted the folder or a parent. `claude -p` and the SDK use them without asking, even in an untrusted folder.
- **MCP servers:** `.mcp.json` names commands to run. Claude Code asks before connecting, but a trusted project's settings can approve them and skip the question. `claude -p` and the SDK connect without asking.
- **Editor config:** `.vscode/tasks.json` runs commands, including on folder open if you've allowed automatic tasks (`task.allowAutomaticTasks`). `.vscode/settings.json` and `launch.json` can name programs too.
- **Git LFS:** `.lfsconfig` can redirect uploads and downloads to an agent-chosen server, unless your git config overrides it. A host push can upload LFS objects there and ask your credential helper for that server's credentials. An `ssh://` URL uses your SSH client.
- **Submodules:** `.gitmodules` controls URLs and paths used by host `git submodule` commands. Review its changes before running them.

Codex's `.codex/`, OpenCode's `opencode.json` and `.opencode/`, and other tools' project settings deserve the same review. Include ignored files such as `.claude/settings.local.json`: `git diff` won't show them.

<details>
<summary>Settings Git LFS reads from .lfsconfig</summary>

Unless overridden by git config: `lfs.url`, `lfs.pushurl`, `remote.<name>.lfsurl`, `lfs.<url>.access`, `lfs.gitprotocol`, `lfs.fetchinclude`, `lfs.fetchexclude`, `lfs.allowincompletepush`, `lfs.skipdownloaderrors` and `lfs.locksverify`. These settings can redirect transfers and connections, though they don't name programs to run.

</details>

## The sandbox home

Each repo's sandbox home is an ordinary host directory, `~/.local/state/pen/<key>/home/`, and the agent writes everything in it. Treat it like an untrusted download:

- **Keep host Git out of it.** The agent can make a Git repo anywhere in the home at any time. Don't `cd` there with a Git-aware shell prompt, open it in an IDE, or run Git there: Git would load that repo's config, which can run commands on the host. At session end, and when you run `pen home`, Pen warns about repos it finds at the home's top level and a few levels into `.claude`, `.codex`, `.config`, `.local/share/opencode` and `.pi`. The scan doesn't look everywhere, and the agent can make a repo after it has looked. Pen doesn't move what it finds, since other sessions may be using the home.
- **Don't run what's in it on the host.** Scripts, binaries and settings there are the agent's. Copy out what you need and review it first.
- **Mind backups.** Transcripts, memory and shell history can hold secrets the agent saw, and the home is backed up with the rest of your home directory. On macOS, exclude Pen's state from Time Machine with `tmutil addexclusion ~/.local/state/pen`.

`pen clean` removes the home. Pen copies the [home seed](home-seed.md) into it from inside the sandbox, without writing to it from the host.

## Shared caches

Every repo's sandbox shares the NuGet cache in `~/.cache/pen/nuget/`. One repo's sandbox can tamper with packages that another repo's sandbox restores from it, for example by replacing a package's assemblies, and the code then runs in that other sandbox. It can also hold NuGet's lock files in the shared scratch folder and stall or fail restores in other sandboxes. It can't reach your host's own NuGet cache: that's never mounted, and the shared cache only takes its path inside the sandbox. Don't point host tools at `~/.cache/pen`. To start fresh, delete `~/.cache/pen/nuget` while no session runs.

## Network and credentials

The allowlist limits destinations, not what the agent sends. AI providers, GitHub and package registries accept uploads with credentials that an attacker can supply. Some toolchains add broad destinations: Go needs `storage.googleapis.com`, which allows uploads through signed URLs. Sites accepting anonymous writes need no credentials at all.

### Matching by name

The proxy matches the hostname in an HTTPS `CONNECT` or plain-HTTP request. It doesn't intercept TLS or inspect the traffic inside a connection. An agent can open a `CONNECT` tunnel to an allowed name, then send a different TLS SNI, or a different HTTP `Host` inside the tunnel. A plain-HTTP request goes out with its `Host` set to the name the proxy matched. A shared CDN or load balancer may still answer. Existing connections can also remain usable. [`deny`](network.md#denying-domains) blocks requests for a name, not every way of reaching the service.

### Open egress

`pen allow '*'` allows any domain name, which gives up the destination limit: the main defence against data being sent somewhere unexpected. Anything the agent can read can then be uploaded to any host that accepts it. Use it only for work where that is acceptable, and prefer naming domains.

In open mode `deny` is weaker still: it blocks the names you list, but any other name for the same service (a CNAME, a mirror, a CDN domain) gets through, besides the [ways past a name](#matching-by-name) above.

Private destinations are checked on every connection. For a name only open egress allows, the proxy resolves it once, refuses it if any address it gets is private (loopback, private and link-local ranges, CGNAT and other reserved ranges) or if it gets none, and connects only to an address it checked. So a DNS answer that changes between lookups (rebinding to a private address) can't redirect the connection. A domain allowed by name still reaches private addresses, even in open mode. Raw IPs stay blocked either way.

The session allowlist doesn't apply when building a [`.pen/Dockerfile`](configuration.md#project-settings). Its build steps reach the network directly, which is part of what you approve.

Use [read-only GitHub tokens](configuration.md#github), scoped to the repos you need. Pen passes tokens through without checking their permissions. Logins or keys you add inside the sandbox carry their usual permissions too.

<details>
<summary>Older Docker Engines can leak DNS queries</summary>

The proxy resolves external names. They shouldn't resolve inside the sandbox itself. Older Docker Engines forwarded DNS from internal networks when the host resolver used a loopback address such as systemd-resolved's `127.0.0.53`. That lets DNS queries carry data out (CVE-2024-29018).

The fix is in 23.0.11 and later 23.0 releases, 25.0.5 and later 25.0 releases, and 26.0 onward, but no 24.x release. Docker Desktop was never affected. The integration suite checks that external names don't resolve.

</details>

## Hidden and replaced files

[`hide` and `[replace]`](configuration.md#hiding-files-from-the-agent) change only what the sandbox sees, with read-only mounts. They're best-effort, and these gaps remain:

- **Case-insensitive filesystems.** Where the filesystem ignores case (macOS's default), another spelling of a hidden file's name (`.ENV` for `.env`) or of a replaced file's target can reach the host's real file past its single-file mount. Pen probes `.pen/` and warns when the filesystem isn't known to be case-sensitive. Hiding the directory resists other spellings. On macOS, any APFS volume, even a case-sensitive one, also reaches a file under another Unicode normalization spelling of its name (precomposed NFC or decomposed NFD), and Pen warns when a hidden or replaced file's name isn't ASCII.
- **`--docker`.** Hidden and replaced files aren't enforced: the agent controls a privileged daemon that can undo the mounts. Pen says so at session start.
- **Tracked files.** A hidden file that git tracks is still in git history, which the agent can read. `git commit -a` in the sandbox would commit the empty or replacement content in its place.
- **Matches are taken at session start.** A file created later isn't hidden, and a replacement is a copy as of the start. More than 1,000 hidden files, hidden directories and replacements in total make the session refuse to start, so an agent that creates enough matching files can stop later sessions from starting.
- **Between Pen's last check and the container starting.** Pen re-checks every hidden and replaced path just before it writes the session's files, and refuses to start if one changed. A change after that, by you or by a concurrent session's agent, can still make Docker create an empty file or directory in the project where a path was removed, or leave a hidden file visible if a parent directory was renamed. Keep the project tree still while a session starts.
- **Extra hard links.** Pen warns when a hidden file has another name, which the agent can read. It doesn't warn about a hard link to a file inside a hidden directory.
- **Anchored patterns.** Renaming a parent directory between sessions dodges a pattern anchored to it (`/config/prod.yaml`). Prefer name patterns (`prod.yaml`) or hide the directory.
- **Symlinked directories.** An anchored literal pattern whose path goes through a symlinked directory hides nothing. Pen warns and doesn't follow the symlink: hide the path it leads to.

## Docker-in-Docker and the git protections

With `--docker`, the agent controls a privileged daemon, and `hide` and `[replace]` aren't enforced (see [Hidden and replaced files](#hidden-and-replaced-files)).

The daemon's proxy, proxy-dind, [serves the repo to the daemon's containers](sessions.md#docker-in-docker) as the session's proxy serves it to the agent, but only to those that bind the project in the usual way, recursively. It serves the repos (the `.git` directories) of [linked worktrees outside the project](sessions.md#linked-worktrees-of-repos-outside-the-project) read-only, from read-only binds: the daemon's containers can run `git status` or `git log` in those worktrees, but not commit, fetch or update their index there, unless they're privileged (below). The agent's own Git, through the session's proxy, can. The daemon's containers can get past proxy-dind:

- **A non-recursive bind** (`--mount type=bind,src=$PWD,dst=/src,bind-recursive=disabled`) or a `local` volume of type `none` with the `bind` option reaches the project's real `.git`, its submodules' repos under it and the clones' `.git`, with no privileges. A container can write their config and hooks, and remove, replace or rename a submodule's checkout or a clone's `.git`, or a directory above one, with the same effect on the agent's filter as [host Git doing so](sessions.md#submodules). It also reaches the project's `.pen/` past Pen's read-only mount over it, so it can write `.pen/config.toml`, which the session-end check doesn't compare, and the files the project's config includes from the working tree, which the check puts back.
- **A privileged container** (`--privileged --pid=host` and `nsenter`) can undo any mount in the daemon, including Pen's read-only mounts over `.pen/` and the filter, and in proxy-dind's container, including its read-only binds of the repos of linked worktrees outside the project, which it can then write.
- **A container that can trace proxy-dind**, started with `--pid=host --cap-add SYS_PTRACE`, can reach proxy-dind's own files through `/proc`, which include the repos of linked worktrees outside the project, but only read-only.
- **Containers can kill or stop proxy-dind.** Docker restarts it, and Pen pauses the agent and the daemon until it's ready, as [for the session's proxy](#when-the-proxy-stops), but each such stop counts towards ending the session, so a container can end it. A container that kills proxy-dind together with the unprivileged process in the daemon it mounts the filter through can leave it waiting on the daemon Pen has paused: the agent then stays paused until Pen ends the session after 2 minutes.

So `--docker` sessions, unlike any other, keep the session-end check, for the project's `.git` and each served clone's: it restores the protected single files, including each clone's `config`, and moves known hazards aside. It also records at the start the hooks in the project's `.git`, its submodule repos under `.git/modules` and each clone's `.git`, and at the end moves aside as `….pen-quarantine` each hook that's new or changed, with how to put it back. A hook you add there yourself while the session runs is moved aside too. Keep host Git out of the project and its clones until the session ends, and in a folder of linked worktrees, out of those worktrees' repos outside the project and all their other worktrees: a hook or setting planted while the session runs can run on the host before the check. `pen worktree add` and `remove` pause `--docker` sessions for their Git calls and check the repo first, as [Git precautions](git-safety.md#while-pen-manages-worktrees) says.

For the repos of linked worktrees outside the project, only a privileged container can write them, but host Git and other sessions change their `.git` while the session runs, so Pen puts nothing back there. It records at the start what in each could make Git run a program, and at the end compares, whether or not the project's own check finishes:

- **Hooks** in the repo's `hooks` and its submodule repos' that are new or changed since the start are moved aside as `….pen-quarantine`, with how to put each back. Hooks named `*.sample` aren't looked at: Git never runs them.
- **Settings** in its `config`, `config.worktree` files and the files they include inside its `.git` that are new since the start are reported in a warning that names the repo and says to keep Git out of all its worktrees, and the check fails, so Pen gives no signing reminder. They stay in place. Pen leaves out the settings Git writes in everyday use, which run nothing: those of branches (but not `branch.*.mergeOptions`), remotes (but not `remote.*.uploadpack`, `remote.*.receivepack` or `remote.*.vcs`) and submodules (but not `submodule.*.update`), the `extensions`, `gc`, `maintenance`, `user`, `pull`, `push`, `fetch`, `rerere`, `index` and `feature` settings, `core` settings such as `repositoryformatversion`, `bare` and `ignorecase`, and `core.worktree` in a submodule's repo. Any other setting you add while the session runs, such as an alias, `core.fsmonitor` or `core.worktree` in the repo's own `config`, is reported too.
- **A `commondir`** that doesn't lead back, and what a shell prompt would run, are moved aside, as in the project's own `.git`.

Pen doesn't compare anything else in those repos, such as `info/`, objects or refs. After a `--docker` session in a folder of linked worktrees, if Pen reports anything in one of those repos, or the session ended without its check, inspect that repo's `.git/config`, its `config.worktree` files and what they include, and its `hooks` and those of its submodule repos under `.git/modules`, and remove what you didn't add, before running Git in it or any of its worktrees.

Project settings that expand access still require approval, and approvals live outside the project. Whether a privileged inner container can reach those records through the Docker VM hasn't been tested.

## Attached shells

[`pen attach`](sessions.md#attaching-to-a-running-session) runs its command through `docker exec`, whose client handles signals itself:

- **Without a terminal** (`pen attach make | tee log`, or a script), Ctrl-C stops Docker's client from relaying output at once. Pen passes the signal on to the command, but anything it prints afterwards is lost, and `pen attach` exits 130 with a warning that the command may still be running.
- **A killed `pen attach`**, as herdr does a second after closing a pane, leaves its command running until it exits or the session ends, and nothing reports it. A session whose agent has exited keeps waiting for that command.

An attached command gets the `GH_TOKEN` the session started with, along with the current `[env]`. A token you've changed since then reaches only new sessions.

## Terminal output

Pen strips control characters from its own messages, but the agent's output reaches your terminal directly. Pen doesn't reset the terminal afterwards. An agent can leave conceal mode or the alternate screen on, hiding the warnings printed next.
