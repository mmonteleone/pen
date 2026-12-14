# Git precautions and recovery

Pen lets an agent change Git history and repository data, while its proxy's git filter refuses the writes that would make host Git run the agent's code: config, hooks, and files that send Git to another directory's. In a session without Docker-in-Docker, that filter is what protects the git dirs, and the session's end checks only the working tree, for repos the agent made there. Containers in a [`--docker` session](limitations.md#docker-in-docker-and-the-git-protections)'s daemon can reach the repo past the filter, so a `--docker` session also saves the files it protects when it starts and checks the repository when it ends. These checks cover known hazards, not every way Git or another host tool could run code.

For the normal commit, review, and signing workflow, see [Git in the sandbox](sessions.md#git-in-the-sandbox). For the wider sandbox boundaries, see [limitations](limitations.md).

- [While a session runs](#while-a-session-runs)
- [At session start](#at-session-start)
- [At session end](#at-session-end): [repos left in the working tree](#repos-left-in-the-working-tree), [moved projects](#moved-or-replaced-projects), [the `--docker` check](#the-docker-in-docker-git-check)
- [When a check or restore fails](#when-a-check-or-restore-fails)
- [While Pen manages worktrees](#while-pen-manages-worktrees)
- [Host precautions](#host-precautions)

## While a session runs

**Without `--docker`**, host Git, IDE Git integrations, and Git-aware shell prompts can run in the repo, its linked worktrees, and its [nested clones](sessions.md#repos-cloned-inside-the-project) while sessions run. The git filter refuses the agent's writes to config, hooks, and files that would send Git elsewhere, such as a `.git/commondir`, and the proxy moves aside a `.git` the agent makes anywhere in the project. What's left:

- **A moment after the agent makes a repo.** The proxy moves it aside within moments, not at once, and only while it runs. Host Git run in that directory in that moment could use it. The [session's end](#at-session-end) moves aside whatever the proxy missed, and `safe.bareRepository = explicit` ([host precautions](#host-precautions)) closes this for bare layouts.
- **Your own config's programs.** Hooks and filter drivers your config names, and a `core.hooksPath` inside the project, can run files the agent can change. Pen [warns at session start](#at-session-start) about a writable hooks path.
- **The agent's commits.** It can still move branches and change what commits contain. Review its work before signing or pushing.

**With `--docker`**, `.git` is untrusted until every `--docker` session in the repo ends, since containers in its daemon can write the git dirs past the filter (see [Docker-in-Docker](limitations.md#docker-in-docker-and-the-git-protections)). A session with [attached shells](sessions.md#how-the-session-ends) hasn't ended until they exit. Keep host Git out of the main checkout, linked worktrees, and nested clones, and in a folder of linked worktrees, out of those worktrees' repos and all their other worktrees too. IDE integrations, Git-aware shell prompts, and [herdr's ahead/behind count](herdr.md#set-up-herdr) run Git too. A container can plant a `.git/commondir` that sends Git to another directory's config and hooks, for example, and the [host settings below](#host-precautions) don't prevent that.

A session without `--docker` refuses a config file included from the working tree, such as `include.path = ../conf/shared.gitconfig`, since the agent could swap it for another file. Move such a file out of the project. A `--docker` session accepts one and [restores it](#protected-files-and-quarantine) at its end, but host Git run before then could read the agent's version.

`pen sign`, `pen clean`, and `pen worktree remove` count a session with attached shells as running. `pen sign` refuses while a session runs in its own directory or a folder holding it, but allows one in another worktree. Pen disables hooks, including [hooks named in config](#hooks-named-in-config), and `core.fsmonitor` for its Git calls. An agent in another worktree can still change the commits and other data being signed. Wait for all sessions to end before signing.

Always use the same path to start Pen in a project. A macOS firmlink such as `/System/Volumes/Data/…`, or a Linux bind mount, can give the same repo a different project key. Sessions started through different paths won't share locks, or a `--docker` session's protected-file baselines or submodule repo lists. Pen then can't account for what the other sessions' agents can write.

### Hooks named in config

Git 2.54 and later can run hooks named in config (`hook.<name>.command`) as well as hook files. Pen disables them for its own Git calls. The git filter refuses the agent's writes to config, so it can't name one. A `--docker` session's end check restores protected config files and quarantines config files Pen can't vouch for, such as new `config.worktree` files or submodule repos made during the session. It checks the files, not the individual hook settings.

Your host Git still runs these hooks. Wait for every session to end before signing, and read quarantined config before putting it back.

<details>
<summary>Hook disabling and concurrent sessions</summary>

Before each Git call, Pen lists the hooks in the config that call reads and passes `hook.<name>.enabled=false` for each. It also disables hooks by event, which Git 2.55 and later support.

A hook added between that listing and the Git call can still run with Git 2.54, for an event newer than Git 2.56, or if the change defeats an event switch by giving a hook the event's name. Worktree add and remove pause `--docker` sessions during their calls. `pen sign` allows sessions in other worktrees to keep running, and a container in a `--docker` session's daemon can write `.git/config` past the git filter. Waiting for every session to end before signing avoids these races too.

</details>

## At session start

Pen warns about one gap without blocking the session:

- **`core.hooksPath` inside the repo.** Hooks outside `.git/hooks`, such as Husky's `.husky`, are ordinary files the agent can change. Pen follows system, global, and repo settings and includes, and warns if the path is writable from the sandbox or can't be resolved. Check those hooks before using host Git. Mounting them read-only wouldn't protect the project files they might call.

The git filter matches names in a Git directory exactly, so on a filesystem that ignores case, the agent's write to `.git/CONFIG` is refused like one to `.git/config`.

The hooks warning covers the main repo and the repos cloned inside the project. Submodules can have the same problem without a warning. Nor does Pen warn about [hooks named in config](#hooks-named-in-config): the sandbox can't write the config they're in, but like any hook, their commands can run project files the agent can change. Pen's own git calls disable hooks, including those.

## At session end

Every session's end checks the project's working tree for repos the sandbox left there. A `--docker` session's end also [checks its git dirs](#the-docker-in-docker-git-check). Read the warnings before using host Git.

### Repos left in the working tree

Once the session's containers are gone, Pen scans the working tree, without running Git, and moves aside each repo the session didn't start with, in case the agent made one while the proxy was stopped. It renames a `.git` to `….pen-quarantine`, renames the `HEAD` of a bare-repo layout, and removes a symlink into the git dir. Each warning says how to put the repo back. Pen also lists the repos the proxy moved aside during the session, up to 20. The check takes about as long as the start's, and also runs when Pen ends a session whose Pen was killed.

Pen leaves the project's own `.git`, its worktrees and submodules, and the nested clones and linked worktrees the session served, as long as each is still what it was at the start. It can't tell a repo you made on the host during the session from one the agent made, so it moves those aside too: make them between sessions. A linked worktree you add during a session without `--docker` stays if the session serves its repo.

The check opens a directory of yours the agent shut (`chmod 000`) with `u+rx`, and reports the change. On macOS, it also removes a `deny delete` ACL Docker Desktop left (exactly `user:<you> deny delete`) where one stops it moving a repo aside.

### Moved or replaced projects

The end check acts only through the directories the session started with, held open rather than followed by path, since another session's agent could swap a directory for a symlink. If a project was moved or replaced during the session, including by a symlink, Pen warns and changes nothing through it. A session whose project directory is renamed, moved, or replaced ends within about a second (see [renames on the host](limitations.md#renames-on-the-host)), unchecked: find where it went and inspect the config and hooks of its git dirs by hand before running Git there.

### The Docker-in-Docker Git check

A `--docker` session's end, and that of a session an older Pen started without the git filter, also checks the repo's git dirs. Pen restores protected files, moves known hazards and new or changed hooks aside as `….pen-quarantine`, and reports paused Git operations for you to inspect. In a folder of linked worktrees, it also checks those worktrees' repos for new hooks and settings (see [Docker-in-Docker](limitations.md#docker-in-docker-and-the-git-protections)). The subsections below cover this check.

### Protected files and quarantine

At a `--docker` session's start, Pen saves the files its end check restores: `config`, `config.worktree`, included config files, `commondir`, and worktree `.git` files, with their submodule equivalents, for the project's repo and for each served clone, including files a clone's config includes from its working tree. Each must be a regular file no larger than 1 MB. At session end, changed versions are quarantined and the saved versions restored. This includes host edits such as `git config`, so make those between sessions.

In every session, Pen refuses Git config includes it can't protect, and names the config file and path involved. This applies to includes of any form or condition that:

- name a file in the working tree, in a session without `--docker`
- name a file in a directory of the repo's `.git`, or one of Git's own state files directly in it, such as `HEAD`, `index`, or `COMMIT_EDITMSG`, which the git filter lets the agent write, or anything in a clone's `.git` or the `.git` of a linked worktree's repo outside the project
- name a writable directory, which the agent could replace with a file
- pass through a symlink the agent can repoint, even if reached through a symlink outside the project
- use `..` after a directory the agent could replace with a symlink, redirecting Git to an unprotected file

A file directly in `.git` under a name Git doesn't use, such as `.git/config.local`, is fine, as the filter keeps it read-only. A `..` out of the including file's own directory or an ancestor, such as `../.gitconfig` in `.git/config`, is allowed in a `--docker` session.

These comparisons cover single files. Hooks get the hook check described above, and `.pen/` relies on a read-only mount and isn't compared. Pen doesn't save the main checkout's `HEAD` and `index`, which can change legitimately, or the `.git` files of [linked worktrees outside the project](sessions.md#linked-worktrees-of-repos-outside-the-project), which it moves aside if they changed.

### Nested repositories and symlinks

Pen scans the whole Git directory for unexpected repositories: a nested `.git`, or a directory Git would treat as a Git directory outside the repo's own layout, its submodules, and their worktree entries. Running Git there could load an agent's config and hooks. A committed symlink can lead you there after a checkout, even if its target didn't exist before.

Nothing in `.git` is skipped, including `objects`, `lfs/objects`, `annex/objects`, and quarantined `.git` directories. Pen refuses unexpected repos at startup. Every session's end moves aside those in the working tree, and a `--docker` session's end those in `.git` too. [Nested clones](sessions.md#repos-cloned-inside-the-project) are expected: Pen gives each the same scan, and a `--docker` session's end checks it as it checks the project's own `.git`. Every directory is listed once, so large LFS or git-annex stores slow startup and teardown, by a little over a second per 50,000 directories in tests.

Project symlinks that lead to directories inside `.git` are refused at startup and **removed**, rather than renamed, at every session's end. Renaming a symlink wouldn't change where it leads. Pen also rejects links it can't resolve safely, including inaccessible paths and targets that aren't valid UTF-8. It prints an `ln -s` command to recreate a removed link when the target can be represented exactly.

<details>
<summary>Symlink resolution and ref names</summary>

The symlink check includes targets that don't exist yet but would lead into `.git` once directories are created. It expands intermediate symlinks as the kernel does: `x/../../.git/foo` counts when `x` leads to a missing `a/b`. Directories are compared by device and inode, so alternate paths such as macOS's `/System/Volumes/Data/…` still count.

Branch and tag names can also create a Git directory layout under `.git/refs` or `.git/logs`: for example, remote branches named `refs/x` and `objects/y` beside `origin/HEAD`. Pen refuses to start and suggests renaming those refs. The git filter refuses the agent's names that would make one, and at a `--docker` session's end, Pen moves that directory's `HEAD` aside and explains the cause.

</details>

Two gaps remain:

- **Repos outside the project and `.git`.** Pen doesn't check symlink targets for repos, and checks the sandbox home only as a tripwire. On every platform the agent can make a repo in the repo's sandbox home, `~/.local/state/pen/<key>/home`, which is a host directory: Git run there uses it with no symlink needed, and a project symlink can lead to it. (On rootless Linux the project's volumes under `~/.local/share/docker/volumes/<key>_*/_data` are host directories too.) Keep host Git out of the sandbox home, as [limitations](limitations.md#the-sandbox-home) explains, and check where a symlink leads before running Git through it. `find . -type l -exec ls -l {} +` lists project symlinks.
- **Repo layouts in tracked files.** A branch can contain `foo/HEAD`, `foo/objects/`, `foo/refs/`, and `foo/config`. Those files arrive only when checked out, and Git run in `foo` may use them as a bare repo. Set `safe.bareRepository = explicit` as described in [host precautions](#host-precautions).

### New submodule repositories and worktree config

The git filter refuses the agent's new submodule repos. A `--docker` session's end moves aside new ones under `.git/modules` or a worktree's `modules`, which the daemon's containers can make: their config and hooks were writable. With concurrent `--docker` sessions, Pen trusts only submodule repos present at the start of **every** open one. It won't restore config from a baseline another agent could already have changed.

A `--docker` session refuses to start if another open `--docker` session has no submodule baseline, and names the session to exit. This can happen with sessions started by an older Pen, before the directory became a repo, or with a different common Git directory.

New `config.worktree` files are quarantined too, including files that first appeared while another session could write them. They can contain commands, even when created by `git worktree add` with `extensions.worktreeConfig` enabled. The exception is the copy `pen worktree add` made, while it still matches what Git wrote. The warning explains how to restore them. `pen sign` has no session baseline and leaves these files alone without warning.

### Paused git operations

At a `--docker` session's end and during `pen sign`, Pen warns about paused rebases, `git am`, cherry-picks, and reverts in the Git directory, worktree entries, and submodule repos. They may be yours, so they stay in place. The sandbox could have written them too. Inspect them before continuing or skipping a step on the host.

Warnings list rebase `exec` lines, custom merge strategies (which git runs as programs), and `git apply` options. A short warning doesn't mean an operation is safe: a pick can bring in code, and a reword opens text in your editor.

Some state files can't wait. `git-prompt.sh` can put their contents into a prompt that the shell expands (bash's `PROMPT_COMMAND` mode or zsh's `PROMPT_SUBST`). The git filter refuses `msgnum`, `end`, `next`, `last`, and `head-name` containing text git wouldn't write as the agent writes them. A `--docker` session's end quarantines them, and `pen sign` stops if it finds them. Ordinary rebase state stays. Tests cover `git-prompt.sh` in bash and zsh. Other prompts, including starship and oh-my-zsh, may read other files and haven't been tested.

### When a check or restore fails

**If the working-tree check can't look everywhere**, say because a directory isn't yours, a name isn't valid UTF-8, or a repo couldn't be moved, Pen warns, naming why. Until a check finishes, Pen won't start a session in the project, or in a folder that holds it or lies inside it, and `pen ps` warns of the session. Don't run Git in the directories it names until you've fixed them, with `chmod u+rwx`, by renaming, or by clearing what stopped the move (a `chflags` or `chattr` flag, a `deny delete` ACL, which `chmod -N` clears on macOS, or a mount). Then run `pen true` in the project to finish the check. If the project has since moved, `pen ps` names the command that ends the session once you've inspected it by hand.

**If a `--docker` session's check can't finish**, because it couldn't look somewhere, move something, or wait out a `pen worktree add` or `remove`, Pen keeps the session pending in the same way. Fix what the warning names, then run `pen true`. If the project or a served repo outside it was moved or replaced, Pen ends the session instead, since nothing could check it again, unless it saved protected files it now can't put back. Then it keeps the session open and names the copies: compare them with what's on disk, then end the session with `rm -r` of its directory, as the message says.

If a protected file can't be restored, Pen keeps its saved copies, refuses new `--docker` sessions, and prints a recovery command. **Run that command as printed, on one line.** It may fix directory permissions and run `pen true` to retry. Running `chmod` separately could let a Git-aware prompt execute planted code before the retry.

If Pen was killed while shells were attached to its session, recovery skips that session until they exit, and `pen true` says how many are attached. Exit them: the last one to exit ends the session and runs its checks, and its terminal shows the warnings. Meanwhile, `pen sign` and `pen clean` refuse, as do new `--docker` sessions and the worktree commands after a `--docker` session. With its Pen gone, nothing watches the proxy either, so the agent could stop it and leave a repo that stays until the session ends.

If a `--docker` session's Git check can't finish at all, Pen ends the session, prints **"git wasn't checked: don't run git here"** with the reason, and runs no host Git itself. Inspect `.git` by hand before using Git. This warning isn't remembered: a later `--docker` session accepts the submodule repos it finds as its baseline, unless saved files are still waiting to be restored.

<details>
<summary>Unreadable directories and filenames that aren't valid UTF-8</summary>

A directory or symlink with a name that isn't valid UTF-8 can't be checked for nested repos. Pen refuses to start if it finds one. If it appears during a session, Pen leaves it in place at the end and reports that Git wasn't checked. On Linux, a branch name with invalid UTF-8 before a `/` creates such a directory under `.git/refs/heads` (and `.git/logs/refs/heads`). Rename the branch before starting Pen. macOS doesn't allow these names. Plain files with such names are allowed in the project, and elsewhere in `.git`. Under `.git/modules` and `.git/worktrees`, any such name is refused, including plain files.

A directory that can be entered but not listed (`chmod 311`) is refused at start. At session end Pen adds `u+rx`, scans it, and reports the change. A project directory that can't be entered at all (`chmod 000`, or a root-owned database directory) is allowed at start because host Git can't enter it either. At session end Pen adds `u+rx` to one that's yours, scans it, and reports the change, as it does a directory that lists its names but can't be entered (`chmod 400`). Pen can't see a repo hidden in one that isn't yours. Inspect it before fixing its mode and using git.

Directories inside `.git` are treated the same way, except under `.git/modules`, which is stricter: unreadable directories there are refused at start and quarantined at end. An unreadable `.git` is refused at start and reported as "wasn't checked" at end.

</details>

## While Pen manages worktrees

With only sessions without `--docker` running, `pen worktree add` and `pen worktree remove` pause and check nothing: the git filter keeps a new worktree's entry read-only to every agent, so plain `git worktree add` and `remove` are fine too. Pen's commands add their own bookkeeping, each checkout's Docker-in-Docker volume and approvals, and the path checks below.

While `--docker` sessions run, the commands are the exceptions to keeping host Git out. They pause the repo's `--docker` sessions with `docker pause`, daemons included, compare protected files with those sessions' saved copies, check for known Git hazards, make the Git calls, and unpause the sessions. Pen refuses to proceed if a protected file has changed or a check couldn't finish.

A paused agent resumes where it was, but network connections can time out. Pen refuses while a `--docker` session is starting or ending, if Docker can't pause it, or while a `--docker` session of another project serves the repo, such as one in a folder of clones that holds it. Pausing with rootless Docker requires cgroup v2. For the everyday workflow, see [Worktrees](worktrees.md).

### Checks before Git

While `--docker` sessions run, both commands compare every saved protected file, except files from a worktree entry whose directory has since been removed. Something else standing in place of the directory doesn't count as removal. Pen only compares these files while sessions run. It waits until session end to restore them.

Then, before adding a worktree, Pen checks the common Git directory for a `commondir` file, unexpected repos, and files that could make Git or a shell prompt run code. It refuses if anything was moved aside or the check couldn't finish, and, with or without `--docker` sessions, if `.git/worktrees` exists but isn't a real directory. Paused Git operations produce warnings. This check doesn't scan the working tree, check `config.worktree` files, or have a session baseline for submodule repos.

The checkout runs with filter drivers, including LFS, hooks, and submodules off. Pen's host Git never fetches missing objects. Pen records the hash of any `config.worktree` Git copied into the new entry, while nothing else can write it. Later `--docker` session checks leave that file alone while it matches. A file containing includes isn't recorded, since agents may be able to change the included files.

Before removal, Pen locks the target worktree against new sessions and refuses if one runs there. It checks the target and its entry again after pausing, then, while `--docker` sessions run, runs the session-end check without a session baseline: the working tree for repos, and the common Git directory as above. A gone worktree needs only the common Git directory check. Pen refuses removal if the check moves anything aside or can't finish.

Removal disables filters and hooks named in both the main checkout's config and the target worktree's config. Git's check for uncommitted work runs `git status` inside the target and reads its config too. Pen refuses a target containing another checkout of the repo, the repo's Git directory, or a directory a sandbox writes. It also refuses a target inside a directory another repo's sandbox writes, whose sessions it doesn't pause. These checks use Pen's directory records and Git's worktree entries rather than relying on a tree listing an agent can change.

### Worktree path checks

Git can select a worktree by a suffix match before comparing real paths, then follow symlinks in the selected entry while deleting files. Pen requires the target entry to name the worktree exactly as Git writes it and refuses if another entry, or the main checkout, could match instead. It repeats the checks once any `--docker` sessions are paused. After a refusal about changed or ambiguous entries, wait for every `--docker` session to end before `git worktree repair` or `git worktree prune`.

<details>
<summary>Path matching, Unicode, and relative entries</summary>

Git treats an entry's `gitdir` minus its final `/.git` as the worktree path. Git uses absolute paths as written and resolves relative paths from the entry. If exactly one entry's path, the main checkout's included, equals the requested path or ends with it after a `/`, Git takes that entry. With `core.ignorecase`, the comparison ignores case. Only when none or several match does Git compare real paths.

Pen requires the target's real path without `.`, repeated separators, or symlinks, or Git's relative form: `../` repeated, then the names leading to the worktree. It checks other entries without regard to case and, on macOS, Unicode form. A symlinked entry, invalid UTF-8 in `gitdir`, or a relative `gitdir` that doesn't resolve causes a refusal. Past a missing directory Git still follows symlinks, including dangling ones, so Pen requires every directory in a relative path to exist.

On macOS, Git normally normalizes paths to Unicode NFC through `core.precomposeunicode`. Pen disables that setting for removal and requires the target's real path to be in NFC. It also uses `LC_ALL=C` for removal and the config lookups: macOS's case-insensitive comparison in a UTF-8 locale can otherwise fold invalid UTF-8 bytes as Latin-1.

If Git removes the entry but leaves files behind, Pen tries to remove them before unpausing any `--docker` sessions, without following symlinks. See [removal failures](worktrees.md#remove-a-worktree) for paths this fallback refuses.

</details>

### Waiting and interrupted commands

`--docker` sessions starting or ending, and `pen sign`, wait up to ten minutes for a worktree add or remove. Other sessions don't wait. If a `--docker` session's teardown times out, the session stays open with Git unchecked until the next session, `pen sign`, `pen clean`, `pen allow`, or `pen deny` in the repo finishes it.

If Pen exits while `--docker` sessions are paused, those same commands unpause them on their next run. Until then, `pen ps` marks them `(paused)`, or `(paused, N attached)` with shells attached. Keep session records for recovery.

## Host precautions

These settings reduce accidental exposure to nested repos, including those the proxy hasn't moved aside yet. They don't make host git safe during a `--docker` session.

```sh
git config --global safe.bareRepository explicit
```

This stops git from discovering a bare repo just because a directory looks like one, such as one an agent makes in the working tree before the proxy renames its `HEAD`. It doesn't stop an ordinary nested `.git` or a planted `.git/commondir`. Don't enter a new subdirectory containing a repo while a session runs: the proxy moves aside a `.git` the agent makes within moments, and every session's end moves nested repos aside.

In VS Code, set `git.autoRepositoryDetection` to `false` or `openEditors` to stop subfolder scans. `openEditors` still discovers repos around files you open. Both settings still allow git in the repo you've opened, so close that repo during `--docker` sessions too.
