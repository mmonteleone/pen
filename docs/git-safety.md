# Git precautions and recovery

If a session ended unexpectedly, check `pen ps`. Exit any attached shells and run `pen true` in the project to finish cleanup. **Keep the session files until recovery succeeds.** They may contain the only good copies of Git config files.

| What happened | Where to start |
|---|---|
| Pen printed a recovery command or couldn't check Git | [When a check or restore fails](#when-a-check-or-restore-fails) |
| You found `.pen-quarantine` in a filename | [Repos in the working tree](#repos-left-in-the-working-tree) · [Protected files](#protected-files-and-quarantine) |
| You moved the project while Pen was running | [Moved or replaced projects](#moved-or-replaced-projects) |
| Pen warned about hooks or an unfinished rebase | [Startup checks](#at-session-start) · [Paused Git operations](#paused-git-operations) |
| You need to add or remove a worktree | [Worktree checks](#while-pen-manages-worktrees) |
| You want to reduce automatic Git activity | [Host precautions](#host-precautions) |

For the everyday commit, review, and signing workflow, see [Git in the sandbox](sessions.md#git-in-the-sandbox). The [limitations](limitations.md) also cover non-Git files that host tools may run.

## While a session runs

**Without `--docker`**, you can use host Git, IDE Git integrations, and Git-aware prompts in the checkout, its linked worktrees, and [nested clones](sessions.md#repos-cloned-inside-the-project). The proxy filters writes to Git config, hooks, and files such as `.git/commondir` that could redirect Git. Take these precautions while you work.

- Avoid running Git in newly created repos. There's a brief window before the proxy moves them aside, and the watcher only works while the proxy runs. Pen [checks again at exit](#at-session-end).
- Review hooks and filter drivers your config already names. They can run files the agent edits. Pen [warns about writable hook paths](#at-session-start).
- Check the agent's work before signing or pushing. It can move branches and change what a commit checks out.

**With `--docker`**, containers can bypass the filter and redirect Git to another directory's config and hooks. Keep host Git out of the main checkout, linked worktrees, and nested clones until every [Docker-in-Docker session](limitations.md#docker-in-docker-and-the-git-protections) ends. For a folder of linked worktrees, this includes each underlying repo and all its other worktrees.

IDE integrations, Git-aware prompts, and [herdr's ahead/behind count](herdr.md#set-up-herdr) also invoke Git. The [host settings below](#host-precautions) can't prevent these tools from loading modified config.

**Wait for all sessions to end before signing.** `pen sign` refuses while a session runs in this checkout or a parent directory. A session in another worktree can still change the commits you sign. For `pen sign`, `pen clean`, and `pen worktree remove`, a session still counts as running until all attached shells exit.

Use the same path to start Pen each time. A macOS firmlink such as `/System/Volumes/Data/…` or a Linux bind mount can give the same repo a second project key. Sessions using different keys don't share locks. Docker-in-Docker sessions under different keys also use separate records of protected files and submodule repos.

### Hooks named in config

Git 2.54 and later can run hooks defined in config (`hook.<name>.command`) as well as hook files. Pen disables both kinds of hooks and `core.fsmonitor` for its own Git calls. Your host Git still runs them.

The Git filter blocks changes to config. Docker-in-Docker containers can bypass it, so Pen restores protected config files and quarantines unexpected ones, including new `config.worktree` files and config in new submodule repos. Pen checks whole files. Review their contents before restoring them.

<details>
<summary>Hook disabling and concurrent sessions</summary>

Before each Git call, Pen lists the hooks in the config that call reads and passes `hook.<name>.enabled=false` for each. It also disables hooks by event, which Git 2.55 and later support.

A hook added between that listing and the Git call can still run with Git 2.54, for an event newer than Git 2.56, or if the change defeats an event switch by giving a hook the event's name. Worktree add and remove pause `--docker` sessions during their calls. `pen sign` allows sessions in other worktrees to keep running, and a container in a `--docker` session's daemon can write `.git/config` past the Git filter. Waiting for every session to end before signing avoids these races too.

</details>

## At session start

**Check any `core.hooksPath` warning before using host Git.** Hooks in a project directory such as `.husky/` are ordinary files the agent can edit. Even a read-only hook can call a script in the working tree.

Pen follows system, global, and repo settings and their includes. It warns if the hooks path is writable from the sandbox or can't be resolved, then lets the session start. This check covers the main repo and nested clones. Submodules and [hooks named in config](#hooks-named-in-config) can run project files without a warning.

The Git filter also blocks alternate spellings such as `.git/CONFIG` on case-insensitive filesystems.

## At session end

Read the warnings before using host Git. Pen checks the working tree after every session. With `--docker` it also [checks Git directories](#the-docker-in-docker-git-check). It also reports on [protected files](configuration.md#what-the-session-end-reports) that were created, replaced, or changed.

### Repos left in the working tree

After removing the containers, Pen scans the working tree without running Git. It moves aside unexpected repos, including ones you created on the host. Clone repos between sessions to avoid this.

| What Pen finds | What it does |
|---|---|
| An unexpected `.git` | Renames it to include `.pen-quarantine` |
| A directory laid out as a bare repo | Renames its `HEAD` |
| A symlink into a Git directory | Removes the link and prints a command to recreate it when possible |
| A directory you own that the agent closed (`chmod 000`) | Adds `u+rx` and reports the change |
| A Docker Desktop ACL preventing a move on macOS | Removes exactly `user:<you> deny delete` and reports it |

Pen keeps the original repo, worktrees, submodules, and nested clones as long as they still match the ones present at startup. A linked worktree added during a session without `--docker` can also stay if the session serves its repo.

Warnings explain how to restore each repo. Pen also lists up to 20 repos the proxy moved aside during the session. This scan takes about as long as the startup scan and runs during recovery too.

### Moved or replaced projects

If you renamed, moved, or replaced the project, **inspect the config and hooks in each Git directory before running Git there**. Pen normally [detects the move](limitations.md#renames-on-the-host) within a second and ends the session without checking the moved project. It only acts on directories it can identify from startup, so another session can't redirect cleanup through a symlink.

### The Docker-in-Docker Git check

Pen restores protected files, quarantines known hazards and new or changed hooks, and reports paused Git operations. For a folder of linked worktrees, it also [compares hooks and settings in the underlying repos](limitations.md#docker-in-docker-and-the-git-protections). Older sessions that started without the Git filter also get this check.

### Protected files and quarantine

Make Git config changes between sessions. Pen quarantines changes to protected files at the end of a `--docker` session and restores its startup copies, even if you made the edits on the host.

Pen saves `config`, `config.worktree`, included config files, `commondir`, worktree `.git` files, and their submodule equivalents. This covers the project's repo and each nested clone, including config files a clone includes from its working tree. Each file must be a regular file no larger than 1 MB.

#### Config includes

Move included config files outside the working tree. A session without `--docker` refuses a working-tree include such as `include.path = ../conf/shared.gitconfig`. A `--docker` session restores it at exit, but host Git could read an agent's version before then.

Pen names the config file and path when it refuses an include. Even conditional includes can't do any of the following.

- name a file in a subdirectory of the project's `.git` or a Git state file such as `HEAD`, `index`, or `COMMIT_EDITMSG`
- name anything inside a nested clone's `.git` or the Git directory of a linked worktree's repo outside the project
- name a writable directory, which the agent could replace with a file
- pass through a symlink the agent can repoint, even if reached through a symlink outside the project
- use `..` after a directory the agent could replace with a symlink, redirecting Git to an unprotected file

A file directly in the project's own `.git` under a name Git doesn't use, such as `.git/config.local`, is fine, as the filter keeps it read-only. A `..` out of the including file's own directory or an ancestor, such as `../.gitconfig` in `.git/config`, is allowed in a `--docker` session.

#### Files outside the restore

Pen checks hooks separately. It relies on a read-only mount for `.pen/` and doesn't compare its contents. The main checkout's `HEAD` and `index` can change during normal use, so Pen doesn't save them. It moves aside changed `.git` files in [linked worktrees of outside repos](sessions.md#linked-worktrees-of-repos-outside-the-project).

### Nested repositories and symlinks

Pen scans the whole Git directory for unexpected repositories: a nested `.git`, or a directory Git would treat as a Git directory outside the repo's own layout, its submodules, and their worktree entries. Running Git there could load an agent's config and hooks. A committed symlink can lead you there after a checkout, even if its target didn't exist before.

At startup, Pen refuses unexpected repos. At exit it moves aside unexpected repos in the working tree and, with `--docker`, inside Git directories too. [Nested clones](sessions.md#repos-cloned-inside-the-project) get the same checks as the main repo.

The Git directory scan includes `objects`, `lfs/objects`, `annex/objects`, and quarantined `.git` directories. Large LFS or git-annex stores can add a little over a second per 50,000 directories in tests.

Pen refuses to start if a project symlink leads to a directory inside `.git`. At exit it **removes the link** because renaming it would leave the target accessible. Pen also rejects links it can't resolve safely, including inaccessible paths and targets that aren't valid UTF-8. It prints an `ln -s` command to recreate a removed link when the target can be represented exactly.

<details>
<summary>Symlink resolution and ref names</summary>

The symlink check includes targets that don't exist yet but would lead into `.git` once directories are created. It expands intermediate symlinks as the kernel does: `x/../../.git/foo` counts when `x` leads to a missing `a/b`. Directories are compared by device and inode, so alternate paths such as macOS's `/System/Volumes/Data/…` still count.

Branch and tag names can also create a Git directory layout under `.git/refs` or `.git/logs`: for example, remote branches named `refs/x` and `objects/y` beside `origin/HEAD`. Pen refuses to start and suggests renaming those refs. The Git filter blocks ref names that would create this layout. If Pen finds one after a `--docker` session, it moves that directory's `HEAD` aside and explains why.

</details>

Two gaps remain:

- **Repos outside the project and `.git`.** Pen doesn't scan symlink targets for repos. A link can lead to the [sandbox home](limitations.md#the-sandbox-home) or, on rootless Linux, a Docker volume under `~/.local/share/docker/volumes/<key>_*/_data`. The agent can plant repos in those host directories. Keep host Git out of them and check links with `find . -type l -exec ls -l {} +` before following them.
- **Repo layouts in tracked files.** A branch can contain `foo/HEAD`, `foo/objects/`, `foo/refs/`, and `foo/config`. Those files arrive only when checked out, and Git run in `foo` may use them as a bare repo. Set `safe.bareRepository = explicit` as described in [host precautions](#host-precautions).

### New submodule repositories and worktree config

The Git filter blocks new submodule repos. Docker-in-Docker containers can still create them under `.git/modules` or a worktree's `modules` directory. Pen moves those repos aside at exit because the containers could write their config and hooks.

When `--docker` sessions overlap, Pen trusts only submodule repos present at the start of **every** open Docker-in-Docker session. This avoids restoring config another agent may already have changed.

A `--docker` session refuses to start if another open `--docker` session has no submodule baseline, and names the session to exit. This can happen with sessions started by an older Pen, before the directory became a repo, or with a different common Git directory.

New `config.worktree` files are quarantined too, including files that first appeared while another session could write them. They can contain commands, even when created by `git worktree add` with `extensions.worktreeConfig` enabled. The exception is the copy `pen worktree add` made, while it still matches what Git wrote. The warning explains how to restore them. `pen sign` has no session baseline and leaves these files alone without warning.

### Paused Git operations

Inspect paused rebases, `git am` operations, cherry-picks, and reverts before continuing or skipping a step on the host. Pen warns about them after `--docker` sessions and during `pen sign`. It checks the main Git directory, worktree entries, and submodule repos. The operations stay in place because they may be yours.

Look for rebase `exec` lines, custom merge strategies (which Git runs as programs), and `git apply` options in the warnings. Even a simple pick can bring in code, and a reword opens text in your editor.

Some prompts expand the contents of Git state files. For example, `git-prompt.sh` can do this in bash's `PROMPT_COMMAND` mode or with zsh's `PROMPT_SUBST`. The Git filter rejects unexpected text in `msgnum`, `end`, `next`, `last`, and `head-name`. Pen quarantines files containing unexpected text after a `--docker` session and stops if it finds such text during `pen sign`. Tests cover `git-prompt.sh` in bash and zsh. Other prompts, including starship and oh-my-zsh, may read other files.

### When a check or restore fails

#### Pen printed a recovery command

**Run the command exactly as printed, on one line.** It may change permissions and run `pen true` to retry. Running `chmod` separately could let a Git-aware prompt execute planted code before the retry. If a restore fails, Pen keeps the saved copies and refuses new `--docker` sessions.

#### Pen says "git wasn't checked: don't run git here"

Inspect `.git` by hand before using host Git. If Pen can't complete the Git check at all, it ends the session and runs no host Git. The warning doesn't persist. A later `--docker` session can accept the submodule repos it finds as its baseline unless saved files still need restoring.

#### `pen ps` lists a pending check

Avoid Git in the named directories. Pen blocks new sessions in the project, its parents, and its subdirectories until the check finishes.

1. Read the warning to find what stopped the check. Common causes include missing directory permissions, filenames with invalid UTF-8, or a mount, file flag (`chflags` or `chattr`), or `deny delete` ACL that prevents a move.
2. Fix the named problem. For instance, restore owner access with `chmod u+rwx` or rename the affected entry. On macOS, `chmod -N` removes **all** ACL entries on a path, so review them first. If a worktree command held up the Docker-in-Docker check, let it finish.
3. Run `pen true` in the project to retry.

If the project moved, inspect it manually and follow the command from `pen ps`. When a project or an outside repo has moved or been replaced, Pen can't retry the Docker-in-Docker check. It ends the session unless protected files still need restoring. In that case, compare the saved copies Pen names with the files on disk before following its instructions to remove the session directory.

#### Shells are still attached

If the host `pen` process died, `pen true` reports how many shells remain. Exit them. The last shell runs the checks and shows the warnings. Until then, nothing monitors the proxy. `pen sign` and `pen clean` refuse to run, and an abandoned `--docker` session also blocks new Docker-in-Docker sessions and worktree changes.

<details>
<summary>Unreadable directories and filenames that aren't valid UTF-8</summary>

A directory or symlink with a name that isn't valid UTF-8 can't be checked for nested repos. Pen refuses to start if it finds one. If it appears during a session, Pen leaves it in place at the end and reports that Git wasn't checked. On Linux, a branch name with invalid UTF-8 before a `/` creates such a directory under `.git/refs/heads` (and `.git/logs/refs/heads`). Rename the branch before starting Pen. macOS doesn't allow these names. Plain files with such names are allowed in the project, and elsewhere in `.git`. Under `.git/modules` and `.git/worktrees`, any such name is refused, including plain files.

A directory that can be entered but not listed (`chmod 311`) is refused at start. At session end Pen adds `u+rx`, scans it, and reports the change. A project directory that can't be entered at all (`chmod 000`, or a root-owned database directory) is allowed at start because host Git can't enter it either. At session end Pen adds `u+rx` to one that's yours, scans it, and reports the change, as it does a directory that lists its names but can't be entered (`chmod 400`). Pen can't see a repo hidden in one that isn't yours. Inspect it before fixing its mode and using Git.

Directories inside `.git` are treated the same way, except under `.git/modules`, which is stricter: unreadable directories there are refused at start and quarantined at end. An unreadable `.git` is refused at start and reported as "wasn't checked" at end.

</details>

## While Pen manages worktrees

When no `--docker` session is running, you can use plain `git worktree add` and `remove`. The filter keeps new worktree entries read-only to existing agents. Pen's commands also check paths and manage Docker volumes and approvals.

During `--docker` sessions, use `pen worktree add` and `pen worktree remove`. Pen pauses the repo's Docker-in-Docker sessions and their daemons, compares protected files with saved copies, and checks for known hazards before calling Git. It refuses if a protected file changed or a check couldn't finish, then resumes paused sessions.

Agents resume where they left off, though network connections can time out. See [pausing and recovery](worktrees.md#pausing-and-recovery) for rootless Docker requirements and what to do if Pen can't pause a session.

### Checks before Git

While `--docker` sessions run, both commands compare protected files against the saved copies. Pen skips files from a worktree entry only if its directory is gone. A replacement at the same path still triggers the check. Pen waits until session end to restore changes.

**Adding a worktree.** Pen always refuses if `.git/worktrees` exists but isn't a real directory. With Docker-in-Docker sessions paused, it checks the common Git directory for a `commondir` file, unexpected repos, and files that could make Git or a shell prompt run code. Pen warns about paused Git operations and refuses to proceed if it moved anything aside or couldn't finish the check.

This check skips the working tree and `config.worktree` files. It has no startup list of submodule repos to compare against.

The checkout runs with filter drivers, including LFS, hooks, and submodules off. Pen's host Git never fetches missing objects. Pen records the hash of any `config.worktree` Git copied into the new entry, while nothing else can write it. Later `--docker` session checks leave that file alone while it matches. A file containing includes isn't recorded, since agents may be able to change the included files.

**Removing a worktree.** Pen blocks new sessions in the target worktree and refuses removal if one already runs there. After pausing any `--docker` sessions, Pen verifies the target and its entry again.

If it paused Docker-in-Docker sessions, Pen also scans the working tree for repos and checks the common Git directory as described above. Only the common Git directory check applies if the worktree is gone. Pen refuses removal if either check moves anything aside or can't finish.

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

These settings reduce accidental exposure to nested repos, including those the proxy hasn't moved aside yet. They don't make host Git safe during a `--docker` session.

```sh
git config --global safe.bareRepository explicit
```

Git will then require an explicit path to use a bare repo. It can still discover nested `.git` directories or follow a planted `.git/commondir`. Avoid running Git in new subdirectories until the watcher has checked them.

In VS Code, set `git.autoRepositoryDetection` to `false` or `openEditors` to stop subfolder scans. `openEditors` still discovers repos around files you open. Both settings still allow Git in the repo you've opened, so close that repo during `--docker` sessions too.
