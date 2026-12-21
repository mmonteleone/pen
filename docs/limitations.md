# Limitations

Pen limits an agent's access to your machine and network. It doesn't make the agent's work safe to run, prevent it from destroying the mounted project, or protect against a deliberate container escape. Use a VM if you need a separate kernel.

## Before you start

- **Keep backups.** The checkout is mounted read-write. An agent can delete files, uncommitted work, and unpushed commits.
- **Check which sessions are running.** You can generally use host Git during ordinary sessions. With [Docker-in-Docker](#docker-in-docker-and-the-git-protections), containers can bypass Git protections, file hiding, and protected paths. Keep host Git, IDE integrations, and Git-aware prompts out of the repo and all worktrees until every `--docker` session ends.
- **Give the sandbox only the credentials it needs.** Tokens and logins retain their usual permissions. Allowed domains can receive uploads.
- **Use file hiding with care.** It has filesystem gaps and doesn't remove secrets from Git history.
- **Review changes before using host tools.** Build scripts, agent settings, and editor config can run commands with your host credentials. Include ignored files in that review. [`protect`](configuration.md#protecting-files-host-tools-act-on) makes the common ones read-only in the sandbox.
- **Treat the sandbox home as untrusted.** It's a host directory the agent writes. Keep host Git, IDEs, and Git-aware shell prompts out of it.

See [configuration](configuration.md) for the settings mentioned here. The boundaries below apply even when a session finishes without warnings.

- [Git during and after a session](#git-during-and-after-a-session): [worktrees and nested clones](#linked-worktrees-and-nested-clones), [session end](#at-session-end), [renames on the host](#renames-on-the-host)
- [When the proxy stops](#when-the-proxy-stops)
- [Project files host tools act on](#project-files-host-tools-act-on)
- [The sandbox home](#the-sandbox-home)
- [Shared caches](#shared-caches)
- [Nested projects](#nested-projects)
- [Network and credentials](#network-and-credentials)
- [Hidden and replaced files](#hidden-and-replaced-files)
- [Protected files](#protected-files)
- [Docker-in-Docker](#docker-in-docker-and-the-git-protections)
- [Attached shells](#attached-shells)
- [Terminal output](#terminal-output)

## Git during and after a session

Even `git status` can run a command from Git config. Pen's proxy blocks writes that could redirect host Git to an agent's config or hooks. This lets you use host Git in an existing checkout during ordinary sessions, with some precautions.

- **Avoid newly created repos.** The watcher needs time to move a new `.git` aside or rename the `HEAD` of a bare repo. Git invoked in that directory can load its config before the watcher acts or [while the proxy is down](#when-the-proxy-stops). Pen checks again at exit.
- **Check for attached shells.** They [keep a session running](sessions.md#how-the-session-ends) even if the agent exits or the host `pen` process dies. This matters especially with `--docker`, where containers can bypass the filter.
- **Verify objects and refs.** The filter blocks edits to existing objects. An agent can still delete refs and objects or add packs, indexes, and loose objects that change what a commit checks out. `git fsck` reports bad objects. Review the agent's commits before signing or pushing.
- **Check directory permissions.** The proxy can grant the owner read, search, and write permissions to inspect a directory and move a `.git` aside. These changes persist. Pen reports any permissions it adds during the final scan.
- **Start Pen through a consistent path.** Different paths to the same project, such as a macOS firmlink or Linux bind mount, can produce separate session locks and protection records. See [concurrent sessions and path aliases](git-safety.md#while-a-session-runs).

Pen disables hooks for its own Git calls, including [hooks named in config](git-safety.md#hooks-named-in-config), but your host Git still runs them, and they can run project files the agent changed. At session start, Pen warns about hooks stored in writable project directories, such as `.husky/`. Review those hooks before host use. Submodules can have writable hooks without a warning. See [startup checks](git-safety.md#at-session-start).

On the host, `git config --global safe.bareRepository explicit` and turning off VS Code's automatic repository detection reduce accidental exposure. They don't make host Git safe during a `--docker` session. See [Git precautions and recovery](git-safety.md) for what Pen checks and how to handle failures.

### Linked worktrees and nested clones

In a [linked worktree](worktrees.md#sessions-in-a-linked-worktree), the agent has read-only access to the main checkout's state and other worktrees' Git entries. This includes entries you add on the host during the session. As a result, `git gc` can report errors for those entries.

In a [folder of linked worktrees](sessions.md#linked-worktrees-of-repos-outside-the-project), Pen moves aside a new worktree's `.git` file unless the session already serves its repo and runs without `--docker`. Pen also moves aside a `.git` file the agent changed, for example through a different spelling on a case-insensitive filesystem. Run `git worktree repair <path>` from the main checkout after sessions end to restore the link.

Clone and replace [nested repos](sessions.md#repos-cloned-inside-the-project) between sessions. Pen moves aside the `.git` of any new clone, including a replacement at the same path. On macOS, exFAT volumes and network shares can reuse inode numbers. Pen may miss a replacement on those filesystems, leaving its Git directory unprotected until the session ends.

### At session end

Pen removes the containers and [checks the working tree](git-safety.md#at-session-end) for unexpected repos. It can move aside repos you created on the host, so clone between sessions. An incomplete check blocks new sessions in the project, its parents, and its subdirectories.

After `--docker` sessions, Pen also restores protected Git files, moves suspicious files aside as `….pen-quarantine`, and warns about paused Git operations. Read the warnings and review the agent's work even if the checks passed.

If the host `pen` process died, exit attached shells first. The last shell runs cleanup. Run `pen true` in the checkout to finish any remaining checks. **Keep saved copies of protected files** and follow [recovery instructions](git-safety.md#when-a-check-or-restore-fails). If Pen says **"git wasn't checked: don't run git here"**, inspect the repo manually before using Git.

### Renames on the host

Wait until sessions end to rename a directory containing a repo.

- **Inside the project**, OrbStack and Docker Desktop for Mac can briefly expose the real `.git` to the agent after a rename. The window lasted up to about 300 milliseconds in tests, until the watcher moved it aside. Linux carries the mounts along with the directory.
- **Moving the project itself or a parent** can expose every repo beneath it on any platform. Pen normally notices within about a second and ends the session. It can't check the moved project. Inspect config and hooks in each Git directory before using host Git.

<details>
<summary>Docker Desktop's <code>deny delete</code> ACLs</summary>

Docker Desktop can leave a `deny delete` ACL on a host directory that once contained a mount. This can happen after sessions started by older versions of Pen. Use `ls -le` to see the entry. If it prevents Pen from moving a `.git` aside during cleanup, Pen removes exactly `user:<you> deny delete`, reports the change, and retries the move.

</details>

## When the proxy stops

While the proxy is down, the watcher can't move new repos aside. Host Git could load one before Pen [pauses the agent](sessions.md#when-pen-pauses-the-agent), usually within two seconds. The final scan moves aside any repos left behind.

The proxy runs as your user so files it creates in `.git` belong to you. Rootless Docker maps only container root to your user. The agent can signal the proxy's processes or exhaust the inotify instances its watcher needs.

Pen can miss stops shorter than half a second or a stop before the proxy first responds (up to about 15 seconds after startup). If the host `pen` process dies, monitoring stops entirely, though Docker still restarts a crashed proxy.

The proxy's container is limited to 1 GiB of memory, which is far more than it typically uses (under 50 MiB serving 69 repos), but renaming very large indexes into several repos at once can still run it short. It then fails the Git request, and if the kernel kills it, Pen counts that as a stop. Where Docker can't set memory limits, as under rootless Docker without the memory controller delegated, it drops the limit with a warning.

## Project files host tools act on

The agent can edit project files that your host tools later act on. [`protect`](configuration.md#protecting-files-host-tools-act-on) makes the ones you list read-only in the sandbox, within [its limits](#protected-files). Review build scripts, `package.json` scripts, and tests, along with these, protected or not:

- **Claude settings:** `.claude/settings.json` and `.claude/settings.local.json` can set hooks, `env`, and helpers such as `apiKeyHelper`. Host Claude Code uses them once you've trusted the folder or a parent. `claude -p` and the SDK use them without asking, even in an untrusted folder.
- **MCP servers:** `.mcp.json` names commands to run. Claude Code asks before connecting, but a trusted project's settings can approve them and skip the question. `claude -p` and the SDK connect without asking.
- **Editor config:** `.vscode/tasks.json` runs commands, including on folder open if you've allowed automatic tasks (`task.allowAutomaticTasks`). `.vscode/settings.json` and `launch.json` can name programs too.
- **Git LFS:** `.lfsconfig` can redirect uploads and downloads to an agent-chosen server, unless your Git config overrides it. A host push can upload LFS objects there and ask your credential helper for that server's credentials. An `ssh://` URL uses your SSH client.
- **Submodules:** `.gitmodules` controls URLs and paths used by host `git submodule` commands. Review its changes before running them.

Codex's `.codex/`, OpenCode's `opencode.json` and `.opencode/`, and other tools' project settings deserve the same review. Include ignored files such as `.claude/settings.local.json`: `git diff` won't show them.

<details>
<summary>Settings Git LFS reads from .lfsconfig</summary>

Unless overridden by Git config: `lfs.url`, `lfs.pushurl`, `remote.<name>.lfsurl`, `lfs.<url>.access`, `lfs.gitprotocol`, `lfs.fetchinclude`, `lfs.fetchexclude`, `lfs.allowincompletepush`, `lfs.skipdownloaderrors`, and `lfs.locksverify`. These settings can redirect transfers and connections, though they don't name programs to run.

</details>

## The sandbox home

Each repo's sandbox home is an ordinary host directory, `~/.local/state/pen/<key>/home/`, and the agent writes everything in it. Treat it like an untrusted download:

- **Keep host Git out of it.** Don't `cd` there with a Git-aware prompt or open it in an IDE. The agent can create a repo anywhere in the home, and Git could run commands from its config.
- **Don't run what's in it on the host.** Scripts, binaries, and settings there are the agent's. Copy out what you need and review it first.
- **Mind backups.** Transcripts, memory, and shell history can hold secrets the agent saw, and the home is backed up with the rest of your home directory. On macOS, exclude Pen's state from Time Machine with `tmutil addexclusion ~/.local/state/pen`.

At session end and when you run `pen home`, Pen warns about repos at the home's top level and a few levels into `.claude`, `.codex`, `.config`, `.local/share/opencode`, and `.pi`. The scan is partial and the agent can create repos afterwards. Pen leaves them in place because other sessions may be using the home.

Pen writes into the home from the host, too: at a start that finds the repo idle, it installs and updates the files [your defaults, selected files and seed](configuration.md#agent-config-the-home-seed) supply, through descriptors pinned to the home, never following a link the agent made in it. What the agent plants there is still the agent's: a hook it installs runs in later sessions with whatever access they have. Nothing in the home gives the sandbox a writable path back to a source file.

- **Selected files are readable everywhere.** Every process in every repo that follows `[home].inherit` can read what you select, and a selected directory shares files added to it later. Pen leaves out known credentials, `.git` entries, and its own data, but other files can hold secrets, and a copied live database can be inconsistent. Select narrow paths. Selecting `.claude/` shares every Claude project's memory with all repos.
- **Sandbox edits count at the next idle refresh.** Pen records a changed or deleted file as the home's own only then, and `pen home --explain` shows it under the next refresh. Until then it still follows its source if the source changes, and a start while a session runs refreshes nothing, so changes can wait as long as some worktree always has a session open.
- **An agent can change a settings file at its first launch,** after which the whole file is the home's own, Pen's default settings included.
- **A preview that doesn't check Docker.** `pen home --explain` never asks Docker, so its preview can say the next start refreshes where a leftover container makes that start skip it.
- **Reset discards without asking.** `pen home reset` replaces the home's version of a path without a prompt. It ends the repo's abandoned sessions first, as `pen clean` does, and refuses while any session runs.
- **An older Pen can overlap a refresh.** A Pen without the admission lock that starts in the same repo at the same moment as a newer one can write the home while the newer one refreshes it. Use one Pen version per repo.
- **Locks.** `pen clean` and `pen home reset` take the project lock exclusive, so each refuses while the other, `pen sign`, `pen worktree add` or `remove`, or a session runs in the repo, and those refuse while it runs.

`pen clean` removes the home and Pen's records of it.

## Shared caches

All sandboxes share `~/.cache/pen/nuget/`. An agent can replace package assemblies that later run in another sandbox, or hold NuGet locks and interrupt other restores.

Inside the sandbox, Pen mounts this cache at the same path your host uses for NuGet. Your host's own cache stays separate. Keep host tools out of `~/.cache/pen`. To reset the shared cache, delete `~/.cache/pen/nuget` while no sessions are running.

## Nested projects

When one session's project is inside another's, such as a session in `/ws/clone` while another runs in `/ws`, the outer session's agent can write in the inner project. A tool in the inner session that reads and writes project files by path, following symlinks, can be raced into reading or writing the inner sandbox home. [CodeGraph](tools.md#codegraph) is such a tool, so Pen doesn't index a project when another project's session is already running in a directory that holds it. Pen can't tell when the outer session starts after the inner one.

Even where Pen builds no index, the inner session's CodeGraph MCP server, if registered, still runs `codegraph serve`, which uses an index that appears in its project later. The outer session's agent can create one itself with `codegraph init` in the inner project and plant a symlink there that points at a file in the inner session's sandbox home. The inner server's watcher then indexes that file into `.codegraph/`, where the outer agent can read it. For a project that runs inside another session's project, leave out `--tool codegraph` (and its MCP registration) in the inner session.

## Network and credentials

Allowed domains can receive anything the agent can read. AI providers, GitHub, and package registries accept uploads with credentials someone else could supply. Go adds `storage.googleapis.com`, where signed URLs allow uploads. Some sites accept anonymous writes.

Use [read-only GitHub tokens](configuration.md#github) scoped to the repos you need. Pen passes tokens through without checking their permissions. Logins and keys you add inside the sandbox carry their usual permissions too.

[Project Dockerfile](configuration.md#extra-software-with-a-dockerfile) builds have direct network access outside the allowlist. Review the build steps before approving them.

### Matching by name

The proxy matches the hostname in an HTTPS `CONNECT` or plain-HTTP request. It doesn't intercept TLS or inspect the traffic inside a connection. An agent can open a `CONNECT` tunnel to an allowed name, then send a different TLS SNI, or a different HTTP `Host` inside the tunnel. A plain-HTTP request goes out with its `Host` set to the name the proxy matched. A shared CDN or load balancer may still answer. Existing connections can also remain usable. [`deny`](network.md#denying-domains) blocks requests for a name, not every way of reaching the service.

### Held requests

While [`pen watch`](network.md#decide-while-the-agent-waits) asks, the proxy holds a request no rule allows for up to 45 seconds. Some clients give up sooner:

| Client | Waits for the proxy |
|---|---|
| curl, Git over HTTPS, Node `fetch`, npm, Go | 60 seconds or longer, so the hold ends first |
| pip | 15 seconds per try, retrying 5 times |
| uv | 10 seconds per try, retrying 3 times |

Other clients, including Cargo and the agents themselves, weren't measured. A retry joins the request already waiting. If the client has given up by the time you answer, `s`, `p`, `g`, and `d` still decide its next try.

- **An agent can flood `pen watch`.** At most 32 host-and-port pairs and 128 connections wait in each session; past that, requests are refused at once. The agent can fill these with names it makes up.
- **`o` and `s` allow by name.** As with any name in `allow`, the host can resolve to a private address and reach it. See [open egress](#open-egress).
- **Held requests are refused** when the session's proxy restarts or stops. They can also time out while `pen watch` saves a rule, if another `pen allow` or `pen deny` is updating the same session.
- **A proxy started by an older Pen can't hold requests.** `pen watch` only shows that session's decisions.

### Open egress

Use `pen allow '*'` only if you're comfortable letting the agent upload data to any public host. A deny rule still blocks the listed name, but other names for the same service can work, including mirrors and CDN domains.

For each connection allowed only by `*`, the proxy resolves the name once. It rejects an empty response or any response containing a private address, including loopback, private, link-local, CGNAT, and other reserved ranges. Connecting only to an address it checked prevents DNS rebinding from redirecting the connection to a private address.

**Explicitly allowed domains can still reach private addresses**, even in open mode. Raw IP addresses remain blocked.

<details>
<summary>Older Docker Engines can leak DNS queries</summary>

The proxy resolves external names. They shouldn't resolve inside the sandbox itself. Older Docker Engines forwarded DNS from internal networks when the host resolver used a loopback address such as systemd-resolved's `127.0.0.53`. That lets DNS queries carry data out (CVE-2024-29018).

The fix is in 23.0.11 and later 23.0 releases, 25.0.5 and later 25.0 releases, and 26.0 onward, but no 24.x release. Docker Desktop was never affected. The integration suite checks that external names don't resolve.

</details>

## Hidden and replaced files

[`hide` and `replace`](configuration.md#hiding-files-from-the-agent) use read-only mounts to change what the sandbox sees. Check these limits before leaving secrets in a project.

- **Git history stays visible.** The agent can read earlier versions of tracked files. Running `git commit -a` in the sandbox can commit the empty file or its replacement.
- **Docker-in-Docker can undo the mounts.** Pen warns at startup if you combine file hiding with `--docker`.
- **Only existing paths match.** Files created later stay visible. Replacements contain a copy of the source as it was at startup. Pen refuses to start with more than 1,000 hidden files, hidden directories, replacements, and [protected](#protected-files) mounts combined. An agent can create enough matching files to prevent future sessions from starting.

### When another path exposes the same file

On a case-insensitive filesystem, including the macOS default, `.ENV` can reach the real `.env` despite a single-file mount. Hiding the containing directory reduces this risk. Pen probes `.pen/` and warns if it can't confirm case sensitivity.

Even case-sensitive APFS volumes accept alternate Unicode spellings (precomposed NFC or decomposed NFD). Pen warns about hidden or replaced files with non-ASCII names on macOS.

| Path | What to watch for |
|---|---|
| Hard link | Another name can expose the file. Pen warns about additional links to individually hidden files, but skips this check inside hidden directories. |
| Anchored pattern | Renaming a parent between sessions defeats `/config/prod.yaml`. Use `prod.yaml` to match at any depth or hide the directory. |
| Symlinked directory | An anchored literal path through the link hides nothing. Pen warns and skips the link. Hide the target path. |

### Changes during startup

Avoid changing the project tree while Pen starts. Pen checks hidden and replaced paths again just before writing the session files and refuses to start if a path changed. If you or another agent remove a path after that check, Docker may create an empty file or directory in its place. Renaming a parent directory can leave a hidden file visible.

## Protected files

[`protect`](configuration.md#protecting-files-host-tools-act-on) uses read-only mounts. It covers only the paths you list, and Pen reports what may have got past them when the session ends. It doesn't restore anything.

- **A missing file can be created.** Pen warns at startup and reports the file at the end. Create it, even empty, to protect it.
- **Another name can reach a protected file.** On case-insensitive filesystems, including the macOS default, `.ENVRC` can write the real `.envrc`. So can another Unicode spelling, or a hard link elsewhere in the project. Pen warns at startup and reports a changed file at the end. Protect the directory instead to block other spellings. Hard links into a protected directory aren't checked.
- **Directories above a nested path stay put.** The agent can't rename or remove `.claude/` while Pen protects `.claude/settings.json`. Renames and hard links across it fail with a cross-device error, and `mv` copies instead.
- **A path the host replaces is briefly unprotected.** An editor's atomic save, `git pull`, or a branch switch drops the path's mount. Pen protects it again about a second later, but anything the agent opened meanwhile stays writable until the session ends. The end lists these paths.
- **Many host changes can end a session.** Each one restarts the session's proxy. After 20 in a session, each restart counts as a [proxy stop](#when-the-proxy-stops).
- **Older Linux kernels report more.** Before Linux 6.8, any proxy restart makes the end list every protected path as unconfirmed.
- **Docker-in-Docker doesn't get the mounts.** Pen warns at startup if you combine `protect` with `--docker`.

## Docker-in-Docker and the Git protections

**Keep host Git out of the project, nested clones, and all worktrees of affected repos until every `--docker` session ends.** A container can change hooks or settings before the final check. Use `pen worktree add` and `remove` for worktree changes. They pause Docker-in-Docker sessions and [check the repo first](git-safety.md#while-pen-manages-worktrees).

The agent controls a privileged daemon. Containers that use ordinary recursive binds see [filtered Git directories](sessions.md#docker-in-docker) through the daemon's proxy, `proxy-dind`. Other containers can bypass the filter, [file hiding](#hidden-and-replaced-files), and [protected paths](#protected-files).

- **A non-recursive bind** (`--mount type=bind,src=$PWD,dst=/src,bind-recursive=disabled`), or a `local` volume of type `none` with the `bind` option, reaches the real `.git` of the project and its clones and submodules, with no privileges. It also reaches `.pen/` past Pen's read-only mount.
- **A privileged container** (`--privileged --pid=host` and `nsenter`) can undo any mount in the daemon or in proxy-dind, including those that keep the repos of linked worktrees outside the project read-only.
- **A container started with `--pid=host --cap-add SYS_PTRACE`** can read those repos through proxy-dind's `/proc`.
- **Containers can kill or stop proxy-dind.** Pen pauses the agent and daemon until it's back, as [for the session's proxy](#when-the-proxy-stops), and each stop counts towards ending the session.

### What Pen checks afterwards

For the project and its nested clones, Pen restores protected files and moves known hazards aside. It quarantines new or changed hooks as `….pen-quarantine`, including hooks you added yourself.

For linked worktrees with repos outside the project, Pen compares the repos with their state at startup. It doesn't restore files there because other sessions and host tools can change them independently.

- **Hooks.** Pen moves new or changed hooks in the repo and its submodules aside and tells you how to restore each one.
- **Settings.** Pen reports new settings in `config`, `config.worktree`, and their included files. The warning names the repo. Pen leaves the settings in place and skips routine changes listed below.
- **Other hazards** include a `commondir` pointing away from the repo and state files a shell prompt could execute. Pen moves these aside too.

<details>
<summary>Settings the comparison leaves out</summary>

Those of branches (but not `branch.*.mergeOptions`), remotes (but not `remote.*.uploadpack`, `remote.*.receivepack`, or `remote.*.vcs`), and submodules (but not `submodule.*.update`), the `extensions`, `gc`, `maintenance`, `user`, `pull`, `push`, `fetch`, `rerere`, `index`, and `feature` settings, `core` settings such as `repositoryformatversion`, `bare`, and `ignorecase`, and `core.worktree` in a submodule's repo.

</details>

The comparison skips `info/`, objects, and refs. If Pen warns about an outside repo or the session ends without a check, inspect that repo's config files and hooks. Remove unexpected changes before running Git in any of its worktrees.

Project settings that expand access still require approval, and approvals live outside the project. Whether a privileged inner container can reach those records through the Docker VM hasn't been tested.

## Attached shells

[`pen attach`](sessions.md#attaching-to-a-running-session) runs its command through `docker exec`, whose client handles signals itself:

- **Without a terminal** (`pen attach make | tee log`, or a script), Ctrl-C stops Docker's client from relaying output at once. Pen passes the signal on to the command, but anything it prints afterwards is lost, and `pen attach` exits 130 with a warning that the command may still be running.
- **Killing `pen attach`**, as herdr does a second after closing a pane, can leave its command running silently until it exits or the session ends. A session whose agent has exited keeps waiting for that command.

An attached command gets the `GH_TOKEN` the session started with, along with the current `[env]`. A token you've changed since then reaches only new sessions.

## Terminal output

Pen strips control characters from its own messages, but the agent's output reaches your terminal directly. Pen doesn't reset the terminal afterwards. An agent can leave conceal mode or the alternate screen on, hiding the warnings printed next.
