# Limitations

Pen limits an agent's access to your machine and network. It doesn't make the agent's work safe to run, prevent it from destroying the mounted project, or protect against a deliberate container escape. Use a VM if you need a separate kernel.

## Before you start

- **Keep backups.** The checkout is mounted read-write. An agent can delete files, uncommitted work, and unpushed commits.
- **Keep host Git out of the repo until every `--docker` session ends**, including linked worktrees, IDE Git integrations, and Git-aware shell prompts. Without `--docker`, host Git can run beside the agent, apart from [a moment after the agent makes a repo](#git-during-and-after-a-session).
- **Give the sandbox only the credentials it needs.** Tokens and logins retain their usual permissions. Allowed domains can receive uploads.
- **Use file hiding with care.** It has filesystem gaps and doesn't remove secrets from Git history.
- **Enable Docker-in-Docker only when needed.** Containers its privileged daemon runs can get past Git and file-hiding protections.
- **Review changes before using host tools.** Build scripts, agent settings, and editor config can run commands with your host credentials. Include ignored files in that review.
- **Treat the sandbox home as untrusted.** It's a host directory the agent writes. Keep host Git, IDEs, and Git-aware shell prompts out of it.

See [configuration](configuration.md) for the settings mentioned here. The boundaries below apply even when a session finishes without warnings.

- [Git during and after a session](#git-during-and-after-a-session): [worktrees and nested clones](#linked-worktrees-and-nested-clones), [session end](#at-session-end), [renames on the host](#renames-on-the-host)
- [When the proxy stops](#when-the-proxy-stops)
- [Project files host tools act on](#project-files-host-tools-act-on)
- [The sandbox home](#the-sandbox-home)
- [Shared caches](#shared-caches)
- [Network and credentials](#network-and-credentials)
- [Hidden and replaced files](#hidden-and-replaced-files)
- [Docker-in-Docker](#docker-in-docker-and-the-git-protections)
- [Attached shells](#attached-shells)
- [Terminal output](#terminal-output)

## Git during and after a session

An agent that could write `.git` could redirect host Git to config or hooks it controls, and then even `git status`, an IDE scan, or a shell prompt would run its code on the host. Pen's proxy refuses those writes as they're made, so host Git can run beside sessions without `--docker`, with these gaps:

- **A moment after the agent makes a repo.** The proxy moves a new `.git` aside, or renames the `HEAD` of a bare-repo layout, within moments rather than at once, and only while it runs (see [when the proxy stops](#when-the-proxy-stops)). Host Git run in that directory in that moment could use the agent's repo. The session's end moves aside what the proxy missed. Set `safe.bareRepository = explicit` to close this for bare layouts.
- **Docker-in-Docker.** Containers in a `--docker` session's daemon can write the git dirs past the proxy. Treat `.git` as untrusted until every `--docker` session in the repo has ended, as [Docker-in-Docker](#docker-in-docker-and-the-git-protections) explains.
- **Attached shells keep a session running** until they exit, even after its agent exits or its Pen is killed. See [how such a session ends](sessions.md#how-the-session-ends).
- **Objects aren't verified.** The agent can't alter the objects a repo starts with, but it can add packs, indexes, or loose objects that change what a commit checks out, and delete refs and objects. `git fsck` reports bad objects. Review its commits before you sign or push.
- **Permissions the proxy adds stay.** To look into a directory and move a `.git` aside, the proxy adds owner read, search, and write permission where they're missing, and doesn't remove them. The session's end does the same and reports each change.
- **Start Pen through a consistent path.** Different paths to the same project, such as a macOS firmlink or Linux bind mount, can produce separate session locks and protection records. See [concurrent sessions and path aliases](git-safety.md#while-a-session-runs).

Pen disables hooks for its own Git calls, including [hooks named in config](git-safety.md#hooks-named-in-config), but your host Git still runs them, and they can run project files the agent changed. At session start, Pen warns about hooks stored in writable project directories, such as `.husky/`. Review those hooks before host use. Submodules can have writable hooks without a warning. See [startup checks](git-safety.md#at-session-start).

On the host, `git config --global safe.bareRepository explicit` and turning off VS Code's automatic repository detection reduce accidental exposure. They don't make host Git safe during a `--docker` session. See [Git precautions and recovery](git-safety.md) for what Pen checks and how to handle failures.

### Linked worktrees and nested clones

In a [linked worktree](worktrees.md#sessions-in-a-linked-worktree), the main checkout's state and other worktrees' entries are read-only to the agent, so `git gc` there may report errors for them. A worktree added on the host during a session is read-only to it until its next session.

In a [folder of linked worktrees](sessions.md#linked-worktrees-of-repos-outside-the-project), Pen moves aside the `.git` file of a worktree added during a session unless the session serves its repo and has no `--docker`, and of a served worktree whose `.git` file the agent changed, as it can through another letter case on a case-insensitive file system. Run `git worktree repair <path>` from the repo's main checkout to restore one.

[Nested clones](sessions.md#repos-cloned-inside-the-project) are served only as they were at the start. Pen moves aside the `.git` of a repo cloned during the session, or removed and cloned again, so Git there finds no repo until you clone it again. On macOS, a project on exFAT or a network share can reuse inode numbers, so a served repo removed and re-cloned during a session may go unguarded until the session ends.

### At session end

A session without `--docker` ends by removing its containers and moving aside each repo in the working tree it didn't start with, including any you made on the host during the session, since Pen can't tell yours from the agent's (see [at session end](git-safety.md#at-session-end)). If the check can't look everywhere, Pen checks again before the next session in the project, or in a folder that holds it or lies inside it.

A `--docker` session's end stops the agent and its daemon, restores protected Git files, moves suspicious files aside as `….pen-quarantine`, and warns about paused Git operations. Read the warnings and review the agent's work before using host Git, even if the checks passed.

If Pen was killed, run `pen true` in the checkout to finish recovery. If it prints a recovery command, follow it and keep the session files: they may hold the only good copies of protected files. If Pen warns **"git wasn't checked: don't run git here"**, inspect the repo manually. Starting another session doesn't establish that it's safe.

A killed session that still has shells attached isn't recovered until they exit. `pen true` says how many are attached, and `pen sign` and `pen clean` refuse meanwhile, as do new `--docker` sessions and the worktree commands after a `--docker` session. The last attached shell to exit ends the session and runs any checks.

### Renames on the host

On OrbStack and Docker Desktop for Mac, renaming a directory that holds a served `.git` during a session can briefly expose the real `.git` to the agent, until the proxy's watcher moves it aside: up to about 300 milliseconds in trials. Linux carries the protection along instead. Renaming the project directory itself, or a directory above it, exposes every repo below it on any platform, until Pen notices within about a second and ends the session. Pen then can't check the moved project, and says so: inspect the config and hooks of its git dirs before running Git there. Make such renames between sessions.

<details>
<summary>Docker Desktop's <code>deny delete</code> ACLs</summary>

Docker Desktop can leave a `deny delete` ACL (`ls -le` lists it) on a host directory that had a mount inside it, as sessions from older versions of Pen did. Where that entry (exactly `user:<you> deny delete`) stops a session's end check from moving a `.git` aside, the check removes it, says so, and moves the `.git`.

</details>

## When the proxy stops

The agent runs as the same user as the proxy and can see its processes, so it can kill or stop it, or use up the inotify instances its watcher needs. Then nothing moves aside a `.git` the agent makes until the proxy runs again or Pen [pauses the agent](sessions.md#when-pen-pauses-the-agent), within about 2 seconds. Host Git run meanwhile in a directory where the agent just made a repo could use it, and the session's end moves aside any left behind. Pen misses stops shorter than half a second, may miss one before the proxy first answers (up to about 15 seconds into a session), and misses every stop once the session's own Pen is killed, though Docker still restarts a proxy that crashes.

The proxy runs as your user because the files it creates in `.git` must be yours on the host, and rootless Docker maps only root in a container to your user.

The proxy's container is limited to 1 GiB of memory, which is far more than it typically uses (under 50 MiB serving 69 repos), but renaming very large indexes into several repos at once can still run it short. It then fails the Git request, and if the kernel kills it, Pen counts that as a stop. Where Docker can't set memory limits, as under rootless Docker without the memory controller delegated, it drops the limit with a warning.

## Project files host tools act on

The agent can edit project files that your host tools later act on. Pen doesn't check or protect these. Review build scripts, `package.json` scripts, and `.envrc`, along with:

- **Claude settings:** `.claude/settings.json` and `.claude/settings.local.json` can set hooks, `env`, and helpers such as `apiKeyHelper`. Host Claude Code uses them once you've trusted the folder or a parent. `claude -p` and the SDK use them without asking, even in an untrusted folder.
- **MCP servers:** `.mcp.json` names commands to run. Claude Code asks before connecting, but a trusted project's settings can approve them and skip the question. `claude -p` and the SDK connect without asking.
- **Editor config:** `.vscode/tasks.json` runs commands, including on folder open if you've allowed automatic tasks (`task.allowAutomaticTasks`). `.vscode/settings.json` and `launch.json` can name programs too.
- **Git LFS:** `.lfsconfig` can redirect uploads and downloads to an agent-chosen server, unless your git config overrides it. A host push can upload LFS objects there and ask your credential helper for that server's credentials. An `ssh://` URL uses your SSH client.
- **Submodules:** `.gitmodules` controls URLs and paths used by host `git submodule` commands. Review its changes before running them.

Codex's `.codex/`, OpenCode's `opencode.json` and `.opencode/`, and other tools' project settings deserve the same review. Include ignored files such as `.claude/settings.local.json`: `git diff` won't show them.

<details>
<summary>Settings Git LFS reads from .lfsconfig</summary>

Unless overridden by git config: `lfs.url`, `lfs.pushurl`, `remote.<name>.lfsurl`, `lfs.<url>.access`, `lfs.gitprotocol`, `lfs.fetchinclude`, `lfs.fetchexclude`, `lfs.allowincompletepush`, `lfs.skipdownloaderrors`, and `lfs.locksverify`. These settings can redirect transfers and connections, though they don't name programs to run.

</details>

## The sandbox home

Each repo's sandbox home is an ordinary host directory, `~/.local/state/pen/<key>/home/`, and the agent writes everything in it. Treat it like an untrusted download:

- **Keep host Git out of it.** The agent can make a Git repo anywhere in the home at any time. Don't `cd` there with a Git-aware shell prompt, open it in an IDE, or run Git there: Git would load that repo's config, which can run commands on the host. At session end, and when you run `pen home`, Pen warns about repos it finds at the home's top level and a few levels into `.claude`, `.codex`, `.config`, `.local/share/opencode`, and `.pi`. The scan doesn't look everywhere, and the agent can make a repo after it has looked. Pen doesn't move what it finds, since other sessions may be using the home.
- **Don't run what's in it on the host.** Scripts, binaries, and settings there are the agent's. Copy out what you need and review it first.
- **Mind backups.** Transcripts, memory, and shell history can hold secrets the agent saw, and the home is backed up with the rest of your home directory. On macOS, exclude Pen's state from Time Machine with `tmutil addexclusion ~/.local/state/pen`.

`pen clean` removes the home. Pen copies the [home seed](home-seed.md) into it from inside the sandbox, without writing to it from the host.

## Shared caches

Every repo's sandbox shares the NuGet cache in `~/.cache/pen/nuget/`. One repo's sandbox can tamper with packages that another repo's sandbox restores from it, for example by replacing a package's assemblies, and the code then runs in that other sandbox. It can also hold NuGet's lock files in the shared scratch folder and stall or fail restores in other sandboxes. It can't reach your host's own NuGet cache: that's never mounted, and the shared cache only takes its path inside the sandbox. Don't point host tools at `~/.cache/pen`. To start fresh, delete `~/.cache/pen/nuget` while no session runs.

## Network and credentials

The allowlist limits destinations, not what the agent sends. AI providers, GitHub, and package registries accept uploads with credentials that an attacker can supply. Some toolchains add broad destinations: Go needs `storage.googleapis.com`, which allows uploads through signed URLs. Sites accepting anonymous writes need no credentials at all.

### Matching by name

The proxy matches the hostname in an HTTPS `CONNECT` or plain-HTTP request. It doesn't intercept TLS or inspect the traffic inside a connection. An agent can open a `CONNECT` tunnel to an allowed name, then send a different TLS SNI, or a different HTTP `Host` inside the tunnel. A plain-HTTP request goes out with its `Host` set to the name the proxy matched. A shared CDN or load balancer may still answer. Existing connections can also remain usable. [`deny`](network.md#denying-domains) blocks requests for a name, not every way of reaching the service.

### Open egress

`pen allow '*'` allows any domain name, which gives up the destination limit: the main defence against data being sent somewhere unexpected. Anything the agent can read can then be uploaded to any host that accepts it. Use it only for work where that is acceptable, and prefer naming domains.

In open mode `deny` is weaker still: it blocks the names you list, but any other name for the same service (a CNAME, a mirror, a CDN domain) gets through, besides the [ways past a name](#matching-by-name) above.

Private destinations are checked on every connection. For a name only open egress allows, the proxy resolves it once, refuses it if any address it gets is private (loopback, private, and link-local ranges, CGNAT, and other reserved ranges) or if it gets none, and connects only to an address it checked. So a DNS answer that changes between lookups (rebinding to a private address) can't redirect the connection. A domain allowed by name still reaches private addresses, even in open mode. Raw IPs stay blocked either way.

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
- **Matches are taken at session start.** A file created later isn't hidden, and a replacement is a copy as of the start. More than 1,000 hidden files, hidden directories, and replacements in total make the session refuse to start, so an agent that creates enough matching files can stop later sessions from starting.
- **Between Pen's last check and the container starting.** Pen re-checks every hidden and replaced path just before it writes the session's files, and refuses to start if one changed. A change after that, by you or by a concurrent session's agent, can still make Docker create an empty file or directory in the project where a path was removed, or leave a hidden file visible if a parent directory was renamed. Keep the project tree still while a session starts.
- **Extra hard links.** Pen warns when a hidden file has another name, which the agent can read. It doesn't warn about a hard link to a file inside a hidden directory.
- **Anchored patterns.** Renaming a parent directory between sessions dodges a pattern anchored to it (`/config/prod.yaml`). Prefer name patterns (`prod.yaml`) or hide the directory.
- **Symlinked directories.** An anchored literal pattern whose path goes through a symlinked directory hides nothing. Pen warns and doesn't follow the symlink: hide the path it leads to.

## Docker-in-Docker and the git protections

With `--docker`, the agent controls a privileged daemon, and `hide` and `[replace]` aren't enforced (see [Hidden and replaced files](#hidden-and-replaced-files)).

The daemon's proxy, proxy-dind, [serves the repo to the daemon's containers](sessions.md#docker-in-docker) as the session's proxy serves it to the agent, but only to containers that bind the project the usual, recursive way. They can get past it:

- **A non-recursive bind** (`--mount type=bind,src=$PWD,dst=/src,bind-recursive=disabled`), or a `local` volume of type `none` with the `bind` option, reaches the real `.git` of the project and its clones and submodules, with no privileges. It also reaches `.pen/` past Pen's read-only mount.
- **A privileged container** (`--privileged --pid=host` and `nsenter`) can undo any mount in the daemon or in proxy-dind, including those that keep the repos of linked worktrees outside the project read-only.
- **A container started with `--pid=host --cap-add SYS_PTRACE`** can read those repos through proxy-dind's `/proc`.
- **Containers can kill or stop proxy-dind.** Pen pauses the agent and daemon until it's back, as [for the session's proxy](#when-the-proxy-stops), and each stop counts towards ending the session.

So `--docker` sessions, unlike any other, keep a session-end check of the project's `.git` and each served clone's. It restores the protected single files, moves known hazards aside, and moves aside as `….pen-quarantine` each hook that's new or changed since the start, including one you added yourself. A hook or setting planted during the session can run on the host before that check, so keep host Git out of the project, its clones, and, in a folder of linked worktrees, those worktrees' repos until the session ends. `pen worktree add` and `remove` pause `--docker` sessions and [check the repo first](git-safety.md#while-pen-manages-worktrees).

Host Git and other sessions change the repos of linked worktrees outside the project while the session runs, so Pen puts nothing back there. It compares them with what they held at the start instead:

- **Hooks** that are new or changed in the repo and its submodule repos are moved aside as `….pen-quarantine`, with how to put each back.
- **Settings** new since the start in its `config`, `config.worktree` files, and the files they include, are reported in a warning naming the repo, and stay in place. Settings Git writes in everyday use, which run nothing, are left out (see below).
- **A `commondir`** that doesn't lead back, and what a shell prompt would run, are moved aside, as in the project's own `.git`.

<details>
<summary>Settings the comparison leaves out</summary>

Those of branches (but not `branch.*.mergeOptions`), remotes (but not `remote.*.uploadpack`, `remote.*.receivepack`, or `remote.*.vcs`), and submodules (but not `submodule.*.update`), the `extensions`, `gc`, `maintenance`, `user`, `pull`, `push`, `fetch`, `rerere`, `index`, and `feature` settings, `core` settings such as `repositoryformatversion`, `bare`, and `ignorecase`, and `core.worktree` in a submodule's repo.

</details>

Pen doesn't compare anything else there, such as `info/`, objects, or refs. If Pen reports anything in one of those repos, or the session ended without its check, inspect that repo's config files and hooks, and remove what you didn't add, before running Git in any of its worktrees.

Project settings that expand access still require approval, and approvals live outside the project. Whether a privileged inner container can reach those records through the Docker VM hasn't been tested.

## Attached shells

[`pen attach`](sessions.md#attaching-to-a-running-session) runs its command through `docker exec`, whose client handles signals itself:

- **Without a terminal** (`pen attach make | tee log`, or a script), Ctrl-C stops Docker's client from relaying output at once. Pen passes the signal on to the command, but anything it prints afterwards is lost, and `pen attach` exits 130 with a warning that the command may still be running.
- **A killed `pen attach`**, as herdr does a second after closing a pane, leaves its command running until it exits or the session ends, and nothing reports it. A session whose agent has exited keeps waiting for that command.

An attached command gets the `GH_TOKEN` the session started with, along with the current `[env]`. A token you've changed since then reaches only new sessions.

## Terminal output

Pen strips control characters from its own messages, but the agent's output reaches your terminal directly. Pen doesn't reset the terminal afterwards. An agent can leave conceal mode or the alternate screen on, hiding the warnings printed next.
