# Git precautions and recovery

Pen lets an agent change Git history and repository data while keeping config and hooks read-only. Some Git files can't be protected in advance, so Pen also checks the repository when a session ends. These checks cover known hazards, not every way Git or another host tool could run code.

For the normal commit, review and signing workflow, see [Git in the sandbox](sessions.md#git-in-the-sandbox). For the wider sandbox boundaries, see [limitations](limitations.md).

- [While a session runs](#while-a-session-runs)
- [At session start](#at-session-start)
- [At session end](#at-session-end)
- [When a check or restore fails](#when-a-check-or-restore-fails)
- [While Pen manages worktrees](#while-pen-manages-worktrees)
- [Host precautions](#host-precautions)

## While a session runs

`.git` is untrusted until every session in the repo ends. A session with [attached shells](sessions.md#how-the-session-ends) hasn't ended until they exit, even if its agent has exited or its Pen was killed. Keep host Git out of the main checkout, all linked worktrees and the [repos cloned inside the project](sessions.md#repos-cloned-inside-the-project). IDE integrations, Git-aware shell prompts and [herdr's ahead/behind count](herdr.md#set-up-herdr) run git too.

Some files can't be protected in advance. For example, a `.git/commondir` file redirects git to another directory's config and hooks. Mounting an empty one would break git, so an agent can create one pointing into the project. The next host `git status` can then run planted code. Pen moves it aside at session end. The [host settings below](#host-precautions) don't prevent this attack.

Config files included from a working tree, such as `include.path = ../conf/shared.gitconfig`, are mounted read-only, but the agent can still replace one that's in a directory below the project directory: it can rename that directory and put another file at the included path. Pen [restores the saved file](#protected-files-and-quarantine) at session end, so only host Git run before then reads the agent's file. This applies to the project's own includes and those of the repos cloned inside it.

`pen sign`, `pen clean` and `pen worktree remove` count a session with attached shells as running. `pen sign` refuses while a session runs in its own directory, but allows one in another worktree. Pen disables hooks, including [hooks named in config](#hooks-named-in-config), and `core.fsmonitor` for its Git calls. An agent in another worktree can still change the commits and other data being signed. Wait for all sessions to end before signing.

Always use the same path to start Pen in a project. A macOS firmlink such as `/System/Volumes/Data/…`, or a Linux bind mount, can give the same repo a different project key. Sessions started through different paths won't share locks, protected-file baselines or submodule repo lists. Pen then can't account for what the other sessions' agents can write.

### Hooks named in config

Git 2.54 and later can run hooks named in config (`hook.<name>.command`) as well as hook files. Pen disables them for its own Git calls. Session checks restore protected config files and quarantine config files Pen can't vouch for, such as new `config.worktree` files or submodule repos made during a session. They check the files, not the individual hook settings.

Your host Git still runs these hooks. Wait for every session to end before signing, and read quarantined config before putting it back.

<details>
<summary>Hook disabling and concurrent sessions</summary>

Before each Git call, Pen lists the hooks in the config that call reads and passes `hook.<name>.enabled=false` for each. It also disables hooks by event, which Git 2.55 and later support.

A hook added between that listing and the Git call can still run with Git 2.54, for an event newer than Git 2.56, or if the change defeats an event switch by giving a hook the event's name. Worktree add and remove pause sessions during their calls. `pen sign` allows sessions in other worktrees to keep running: on a case-insensitive filesystem an agent can change `.git/config`, and on any filesystem a session predating a worktree can write that worktree's entry, including `config.worktree` and `commondir`. Waiting for every session to end before signing avoids these races too.

</details>

## At session start

Pen warns about two gaps without blocking the session:

- **Case-insensitive filesystems** (macOS's default). Writing `.git/CONFIG` can change `.git/config` despite its read-only mount. Pen probes the Git directory and warns if names are case-insensitive or the check fails. It restores the file at session end, but host Git would read the changed version until then. Directory mounts (`.git/hooks`, `.pen/`) resisted alternate spellings in integration tests on OrbStack. This hasn't been tested on Docker Desktop.
- **`core.hooksPath` inside the repo.** Hooks outside `.git/hooks`, such as Husky's `.husky`, are ordinary files the agent can change. Pen follows system, global and repo settings and includes, and warns if the path is writable from the sandbox or can't be resolved. Check those hooks before using host Git. Mounting them read-only wouldn't protect the project files they might call.

The hooks warning covers the main repo and the repos cloned inside the project. Submodules can have the same problem without a warning. Nor does Pen warn about [hooks named in config](#hooks-named-in-config): the sandbox can't write the config they're in, but like any hook, their commands can run project files the agent can change. Pen's own git calls disable hooks, including those.

## At session end

Read the warnings before using host Git. Pen restores protected files, moves known hazards aside as `….pen-quarantine`, and reports paused git operations for you to inspect. After a `--docker` session it also moves aside the hooks in the project's `.git` and each served clone's that weren't there at the start or have changed, and checks the repos of linked worktrees outside the project for hooks and settings that weren't there at the start, with a warning naming each such repo whose settings you must remove before running Git in any of its worktrees (see [Docker-in-Docker](limitations.md#docker-in-docker-and-the-git-protections)).

### Protected files and quarantine

Pen saves the individually mounted files at session start: `config`, `config.worktree`, included config files, `commondir` and worktree `.git` files, including submodule equivalents and the files the config of a repo cloned inside the project includes from its working tree. In a [`--docker` session](limitations.md#docker-in-docker-and-the-git-protections) it also saves each served clone's `config` and `config.worktree` and its worktree entries' `commondir` and `config.worktree`, which the daemon's containers can reach. Each must be a regular file no larger than 1 MB. At session end, changed versions are quarantined and the saved versions restored. This includes host edits such as `git config`, so make those between sessions.

Pen refuses Git config includes it can't protect, and names the config file and path involved. This applies to includes of any form or condition that:

- name a writable directory, which the agent could replace with a file
- pass through a symlink the agent can repoint, even if reached through a symlink outside the project
- use `..` after a directory the agent could replace with a symlink, redirecting Git to an unprotected file

A `..` out of the including file's own directory or an ancestor, such as `../.gitconfig` in `.git/config`, is allowed.

These comparisons cover single files only. The contents of `hooks` and `.pen/` rely on directory mounts and aren't compared, but for the hooks of a `--docker` session's project and served clones. In a linked worktree, Pen's proxy keeps the main checkout's `HEAD` and `index` read-only to the agent (with Docker-in-Docker, proxy-dind does so for its containers). Pen doesn't save or compare these because they can change legitimately. The `.git` files of [linked worktrees of repos outside the project](sessions.md#linked-worktrees-of-repos-outside-the-project) aren't restored: host Git removes them with their worktrees. Pen leaves each where it is at session end only while it holds what it held at the start, and moves it aside otherwise.

### Nested repositories and symlinks

Pen scans the whole Git directory for unexpected repositories: a nested `.git`, or a directory Git would treat as a Git directory outside the repo's own layout, its submodules and their worktree entries. Running Git there could load an agent's config and hooks. A committed symlink can lead you there after a checkout, even if its target didn't exist before.

Nothing in `.git` is skipped, including `objects`, `lfs/objects`, `annex/objects` and quarantine directories. Pen refuses unexpected repos at startup and moves them aside at session end. A plain clone inside the project is expected: Pen serves its `.git` through the proxy, gives it the same scan, and leaves it in place at session end while it's still the directory the session started with (see [repos cloned inside the project](sessions.md#repos-cloned-inside-the-project)). After a `--docker` session, Pen also checks each clone it leaves as it checks the project's own `.git`: repos inside it, a `commondir`, submodule repos and what a shell prompt would run. `pen sign` and `pen worktree remove` leave in place the clones a session would serve. They also leave in place a clone a session wouldn't serve as it is now, but refuse until you've dealt with it. It also scans quarantined `.git` directories. Every directory is listed once, so large LFS or git-annex stores slow startup and teardown. Tests measured a little over a second per 50,000 directories.

Project symlinks that lead to directories inside `.git` are refused at startup and **removed**, rather than renamed, at session end. Renaming a symlink wouldn't change where it leads. Pen also rejects links it can't resolve safely, including inaccessible paths and targets that aren't valid UTF-8. It prints an `ln -s` command to recreate a removed link when the target can be represented exactly.

<details>
<summary>Symlink resolution and ref names</summary>

The symlink check includes targets that don't exist yet but would lead into `.git` once directories are created. It expands intermediate symlinks as the kernel does: `x/../../.git/foo` counts when `x` leads to a missing `a/b`. Directories are compared by device and inode, so alternate paths such as macOS's `/System/Volumes/Data/…` still count.

Branch and tag names can also create a Git directory layout under `.git/refs` or `.git/logs`: for example, remote branches named `refs/x` and `objects/y` beside `origin/HEAD`. Pen refuses to start and suggests renaming those refs. At session end, it moves that directory's `HEAD` aside and explains the cause.

</details>

Two gaps remain:

- **Repos outside the project and `.git`.** Pen doesn't check symlink targets for repos, and checks the sandbox home only as a tripwire. On every platform the agent can make a repo in the repo's sandbox home, `~/.local/state/pen/<key>/home`, which is a host directory: Git run there uses it with no symlink needed, and a project symlink can lead to it. (On rootless Linux the project's volumes under `~/.local/share/docker/volumes/<key>_*/_data` are host directories too.) Keep host Git out of the sandbox home, as [limitations](limitations.md#the-sandbox-home) explains, and check where a symlink leads before running Git through it. `find . -type l -exec ls -l {} +` lists project symlinks.
- **Repo layouts in tracked files.** A branch can contain `foo/HEAD`, `foo/objects/`, `foo/refs/` and `foo/config`. Those files arrive only when checked out, and Git run in `foo` may use them as a bare repo. Set `safe.bareRepository = explicit` as described in [host precautions](#host-precautions).

### New submodule repositories and worktree config

New submodule repos under `.git/modules` or a worktree's `modules` are moved aside at session end: their config and hooks were writable. With concurrent sessions, Pen trusts only submodule repos present at the start of **every** open session. It won't restore config from a baseline another agent could already have changed.

Pen refuses to start if an open session has no submodule baseline, and names the session to exit. This can happen with sessions started by an older Pen, before the directory became a repo, or with a different common Git directory.

New `config.worktree` files are quarantined too, including files that first appeared while another session could write them. They can contain commands, even when created by `git worktree add` with `extensions.worktreeConfig` enabled. The exception is the copy `pen worktree add` made, while it still matches what Git wrote. The warning explains how to restore them. `pen sign` has no session baseline and leaves these files alone without warning.

### Paused git operations

At session end and during `pen sign`, Pen warns about paused rebases, `git am`, cherry-picks and reverts in the Git directory, worktree entries and submodule repos. They may be yours, so they stay in place. The sandbox could have written them too. Inspect them before continuing or skipping a step on the host.

Warnings list rebase `exec` lines, custom merge strategies (which git runs as programs), and `git apply` options. A short warning doesn't mean an operation is safe: a pick can bring in code, and a reword opens text in your editor.

Some state files can't wait. `git-prompt.sh` can put their contents into a prompt that the shell expands (bash's `PROMPT_COMMAND` mode or zsh's `PROMPT_SUBST`). Pen quarantines `msgnum`, `end`, `next`, `last` and `head-name` containing text git wouldn't write, and `pen sign` stops if it finds them. Ordinary rebase state stays. Tests cover `git-prompt.sh` in bash and zsh. Other prompts, including starship and oh-my-zsh, may read other files and haven't been tested.

### When a check or restore fails

If a protected file can't be restored, Pen keeps its saved copies, refuses new sessions and prints a recovery command. **Run that command as printed, on one line.** It may fix directory permissions and run `pen true` to retry. Running `chmod` separately could let a Git-aware prompt execute planted code before the retry.

If Pen was killed while shells were attached to its session, recovery skips that session: `pen true` and other commands warn how many shells are attached and that it wasn't ended, and treat its check as unfinished, so new sessions, `pen sign` and `pen worktree add` and `remove` in the repo refuse. Exit the attached shells. The last one to exit ends the session and runs the check, and its terminal shows the warnings.

If the Git check can't finish, Pen ends the session, prints **"git wasn't checked: don't run git here"** with the reason, and runs no host Git itself. Inspect `.git` by hand before using git. This warning isn't remembered: a later session accepts the submodule repos it finds as its baseline, other than any that a session still open didn't have at its start, unless saved files are still waiting to be restored.

<details>
<summary>Unreadable directories and filenames that aren't valid UTF-8</summary>

A directory or symlink with a name that isn't valid UTF-8 can't be checked for nested repos. Pen refuses to start if it finds one. If it appears during a session, Pen leaves it in place at the end and reports that Git wasn't checked. On Linux, a branch name with invalid UTF-8 before a `/` creates such a directory under `.git/refs/heads` (and `.git/logs/refs/heads`). Rename the branch before starting Pen. macOS doesn't allow these names. Plain files with such names are allowed in the project, and elsewhere in `.git`. Under `.git/modules` and `.git/worktrees`, any such name is refused, including plain files.

A directory that can be entered but not listed (`chmod 311`) is refused at start. At session end Pen adds `u+rx`, scans it and reports the change. A project directory that can't be entered at all (`chmod 000`, or a root-owned database directory) is allowed because host Git can't enter it either. Pen can't see a repo hidden there. Inspect it before fixing its mode and using git.

Directories inside `.git` are treated the same way, except under `.git/modules`, which is stricter: unreadable directories there are refused at start and quarantined at end. An unreadable `.git` is refused at start and reported as "wasn't checked" at end.

</details>

## While Pen manages worktrees

`pen worktree add` and `pen worktree remove` are the exceptions to waiting for every session to end before host Git. They pause the repo's sessions with `docker pause`, including containers inside each Docker-in-Docker daemon. They compare protected files with the sessions' saved copies, run checks for known Git hazards, make the Git calls and unpause the sessions. Pen refuses to proceed if a protected file has changed or a check couldn't finish.

Pausing matters because agents can write new worktree entries in `.git/worktrees`, and on a case-insensitive filesystem can change `.git/config` through `.git/CONFIG`. Entries created after a session started remain writable by that agent until it exits. Keep other host Git out of new worktrees too.

A paused agent resumes where it was, but network connections can time out. Pen refuses while a session is starting or ending, or if Docker can't pause it. Pausing with rootless Docker requires cgroup v2. Exit the sessions before retrying when pausing isn't available. For the everyday workflow, see [Worktrees](worktrees.md).

### Checks before Git

Both commands compare every saved protected file, except files from a worktree entry whose directory has since been removed. Something else standing in place of the directory doesn't count as removal. Pen only compares these files while sessions run. It waits until session end to restore them.

Before adding a worktree, Pen checks the common Git directory for a `commondir` file, unexpected repos and files that could make Git or a shell prompt run code. It refuses if anything was moved aside, the check couldn't finish or `.git/worktrees` exists but isn't a real directory. Paused Git operations produce warnings. This check doesn't scan the working tree, check `config.worktree` files or have a session baseline for submodule repos.

The checkout runs with filter drivers, including LFS, hooks and submodules off. Pen's host Git never fetches missing objects. While sessions are paused, Pen records the hash of any `config.worktree` Git copied into the new entry. Later session checks leave that file alone while it matches. A file containing includes isn't recorded, since agents may be able to change the included files.

Before removal, Pen locks the target worktree against new sessions and refuses if one runs there. It checks the target and its entry again after pausing, then runs the session-end check without a session baseline: the working tree for repos, and the common Git directory as above. A gone worktree needs only the common Git directory check. Pen refuses removal if the check moves anything aside or can't finish.

Removal disables filters and hooks named in both the main checkout's config and the target worktree's config. Git's check for uncommitted work runs `git status` inside the target and reads its config too. Pen refuses a target containing another checkout of the repo, the repo's Git directory or a directory a sandbox writes. It also refuses a target inside a directory another repo's sandbox writes, whose sessions it can't pause. These checks use Pen's directory records and Git's worktree entries rather than relying on a tree listing an agent can change.

### Worktree path checks

Git can select a worktree by a suffix match before comparing real paths, then follow symlinks in the selected entry while deleting files. Pen requires the target entry to name the worktree exactly as Git writes it and refuses if another entry, or the main checkout, could match instead. It repeats the checks while sessions are paused. After a refusal about changed or ambiguous entries, wait for every session to end before `git worktree repair` or `git worktree prune`.

<details>
<summary>Path matching, Unicode and relative entries</summary>

Git treats an entry's `gitdir` minus its final `/.git` as the worktree path. Git uses absolute paths as written and resolves relative paths from the entry. If exactly one entry's path, the main checkout's included, equals the requested path or ends with it after a `/`, Git takes that entry. With `core.ignorecase`, the comparison ignores case. Only when none or several match does Git compare real paths.

Pen requires the target's real path without `.`, repeated separators or symlinks, or Git's relative form: `../` repeated, then the names leading to the worktree. It checks other entries without regard to case and, on macOS, Unicode form. A symlinked entry, invalid UTF-8 in `gitdir`, or a relative `gitdir` that doesn't resolve causes a refusal. Past a missing directory Git still follows symlinks, including dangling ones, so Pen requires every directory in a relative path to exist.

On macOS, Git normally normalizes paths to Unicode NFC through `core.precomposeunicode`. Pen disables that setting for removal and requires the target's real path to be in NFC. It also uses `LC_ALL=C` for removal and the config lookups: macOS's case-insensitive comparison in a UTF-8 locale can otherwise fold invalid UTF-8 bytes as Latin-1.

If Git removes the entry but leaves files behind, Pen tries to remove them before unpausing, without following symlinks. See [removal failures](worktrees.md#remove-a-worktree) for paths this fallback refuses.

</details>

### Waiting and interrupted commands

Sessions starting or ending, and `pen sign`, wait up to ten minutes for a worktree add or remove. If teardown times out, the session stays open with Git unchecked until the next session, `pen sign`, `pen clean`, `pen allow` or `pen deny` in the repo finishes it.

If Pen exits while sessions are paused, those same commands unpause them on their next run. Until then, `pen ps` marks them `(paused)`, or `(paused, N attached)` with shells attached. Keep session records for recovery.

## Host precautions

These settings reduce accidental exposure to nested repos. They don't make host git safe during a session.

```sh
git config --global safe.bareRepository explicit
```

This stops git from discovering a bare repo just because a directory looks like one. It doesn't stop an ordinary nested `.git` or a planted `.git/commondir`. Wait until every session ends before entering a new subdirectory containing a repo. Pen moves nested repos aside at session end.

In VS Code, set `git.autoRepositoryDetection` to `false` or `openEditors` to stop subfolder scans. `openEditors` still discovers repos around files you open. Both settings still allow git in the repo you've opened, so close that repo during sessions too.
