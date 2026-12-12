# Worktrees

Use a linked Git worktree for each parallel task so agents edit separate checkouts. You can create, list and remove worktrees from the host while agents run. Pen reads Git's files to list them, and pauses `--docker` sessions when adding or removing one. These commands also work when your user or project config has errors.

From your repo's main checkout:

```sh
pen worktree add ../myrepo-feature -b feature
cd ../myrepo-feature
pen claude
```

In another host terminal, run `pen worktree list` to see the checkouts and their sessions, or create another worktree. When the feature worktree's session has ended and you've saved any work you need:

```sh
cd ../myrepo
pen worktree remove ../myrepo-feature
```

Removal keeps the branch, but deletes the checkout, including ignored files, and its Docker-in-Docker data. While a `--docker` session runs in the repo, wait for it to end before other host Git commands, including merging or pushing; IDE Git integrations and Git-aware shell prompts need to wait too. `pen sign` waits for the sessions in its own checkout to end.

- [Why Pen has worktree commands](#why-pen-has-worktree-commands)
- [What worktrees share](#what-worktrees-share)
- [Sessions in a linked worktree](#sessions-in-a-linked-worktree)
- [Create a worktree](#create-a-worktree)
- [List worktrees](#list-worktrees)
- [Remove a worktree](#remove-a-worktree)
- [Pausing and recovery](#pausing-and-recovery)

## Why Pen has worktree commands

A linked worktree is plain Git. `git worktree add` and `remove` work fine between sessions, and while only sessions without `--docker` run: Pen's proxy keeps config, hooks and new worktrees' entries read-only to their agents, so host Git there runs nothing an agent wrote. Pen adds its own commands because those two Git commands are unsafe while a `--docker` session runs, and because Pen keeps per-checkout data that Git doesn't know about.

**Git trusts files an agent can write.** Containers in a `--docker` session's daemon can write `.git` past Pen's proxy, so config, hooks, filter drivers and `core.fsmonitor` can all be agent-controlled. Running host Git there can execute them with your privileges. This is why Pen asks you to keep host Git out of the repo while `--docker` sessions run. See [what Pen protects](limitations.md#git-during-and-after-a-session).

Worktrees are the exception because you need to create and remove them while agents work. To make that safe, `pen worktree add` and `remove` do what plain Git can't:

- **Pause `--docker` sessions.** Pen pauses every `--docker` session in the repo, with its daemon, for the Git call, so nothing can change the files between Pen's checks and Git's use of them. Other sessions aren't paused, except one an earlier Pen without the git filter started, which is paused and checked like a `--docker` session.
- **Check first.** While it has `--docker` sessions paused, Pen compares protected files with each one's saved copies and scans for known hazards, such as unexpected nested repos and files that could make Git or a shell prompt run code. It refuses if anything changed or couldn't be checked.
- **Disable code execution.** Pen's Git calls run with hooks, filters and submodules off, and with no fetching.
- **Validate removal targets.** Git can pick a worktree by suffix match and then follow symlinks in the entry while deleting. Pen requires the entry to name the worktree exactly, and refuses targets that contain another checkout, the Git directory or a directory a sandbox writes.

Pen also manages what Git doesn't track. Each checkout has its own Docker-in-Docker data and project approvals, which `pen worktree remove` cleans up and plain `git worktree remove` leaves behind. `pen worktree list` adds each worktree's session state (`running`, `idle`) to what Git would show.

`pen worktree list` never runs Git. It reads Git's files directly, treating what it finds as untrusted, so it's safe at any time and works when your config has errors. Other host Git commands, including `git worktree list`, need every `--docker` session in the repo to end first. See [Git precautions and recovery](git-safety.md#while-pen-manages-worktrees) for the checks in detail.

## What worktrees share

| State | Scope |
|---|---|
| Files being edited | Separate checkout per worktree |
| Git objects, refs and history | Shared across the repo |
| Agent logins, settings and home caches | One [sandbox home](configuration.md#sandbox-home) for the repo |
| Tool images | Reused across projects selecting the same tools |
| `.pen/` settings | Each checkout has its own files |
| Project approvals | Stored per checkout, with [matching approvals reused](configuration.md#approving-project-settings) automatically |
| Local `pen allow` and `pen deny` updates | That checkout's sessions, or all projects with `--global` |
| Docker-in-Docker daemon, images and volumes | Separate per checkout, with one `--docker` session at a time in each |

Worktrees keep edits apart, but shared Git data and the sandbox home let agents affect each other's state. Worktrees of bare repos are unsupported. Always use the same path to start Pen in a repo. [Path aliases can produce separate session records](git-safety.md#while-a-session-runs).

## Sessions in a linked worktree

Pen's proxy serves the repo's `.git` to a session in a linked worktree, as it does a main checkout's, at the path where it is. The agent can commit, branch, tag, rebase, stash and bisect, changing what all worktrees share (objects, branches and tags) and its own worktree's state. The main checkout's `HEAD`, index and other state, every other worktree's entry, and the repo's config and hooks are read-only to it. The worktree's `.git` file is read-only too, and Pen moves it aside if it changes during the session. The agent can't add, lock, move, repair, remove or prune worktrees: run those on the host. In a main checkout, the agent can likewise change only the entries of the worktrees inside it.

A worktree you add on the host while a session runs in another checkout of the repo is read-only to that session's agent until its next session. In a folder of linked worktrees, one you add inside the folder while a session without `--docker` runs there stays if the session serves its repo; a `--docker` session moves aside its `.git` file, so add worktrees there between `--docker` sessions. A `.git` file whose path goes through a symlink outside the project, as some workspace scripts write, works too. See [linked worktrees of repos outside the project](sessions.md#linked-worktrees-of-repos-outside-the-project) for a folder of worktrees of several repos, and [limitations](limitations.md#git-during-and-after-a-session) for what the agent can't do there.

## Create a worktree

```text
pen worktree add <path> [-b <branch> | --detach] [<commit-ish>]
```

- Use `-b feature` to create a branch from `<commit-ish>`, or from `HEAD` when omitted.
- Use `--detach` for a checkout without a branch.
- Without either option, Git checks out `<commit-ish>` if you supply one. Otherwise it uses a branch named after the path's last component, creating it from `HEAD` if needed.

Run from the main checkout or any linked worktree. The destination must not exist, and its parent must exist. Put it beside the repo, as `../myrepo-feature`: Pen refuses paths inside any Git working tree or a directory a sandbox writes, including Pen's state and caches.

The checkout differs from plain `git worktree add` in these ways:

- **No tracking setup.** Even a branch created from a remote branch has no upstream. Set one with `git branch --set-upstream-to` after every `--docker` session ends.
- **No filters or submodule checkout.** To download LFS files, run `git lfs pull` in a session in the new worktree. Until then they stay pointers. Initialize submodules on the host between sessions.
- **No host fetches.** A partial (blobless) clone must already have the objects the checkout needs. Otherwise fetch them, or use plain `git worktree add`, between sessions.

Refs may have been moved by an agent, so review the new checkout like any agent's work. If creation fails after Git makes the entry, Pen leaves the partial worktree and prints a `pen worktree remove --force <path>` command.

## List worktrees

```sh
pen worktree list
```

This works from the main checkout or any worktree. It never runs Git, so you can use it while sessions run. It prints a `PATH`, `BRANCH`, `STATE` table with the main checkout first, then linked worktrees sorted by path. Columns are aligned on a terminal and tab-separated when piped, and `--no-header` leaves out the header row.

| State | Meaning |
|---|---|
| `running` | A session is running there |
| `idle` | No running session is recorded there |
| `prunable` | The directory is gone. Use `pen worktree remove <path>` to remove its entry |
| `unreadable` | Pen can't read the entry and shows the entry's own path |

The branch field shows `(detached)` for a detached checkout or `(unknown)` if Pen can't read `HEAD`. An `idle` worktree may still have an abandoned session left by a killed Pen, which `pen ps` lists marked `(pen exited)`, with how to end it. If a Pen was killed there, run `pen true` in that worktree to [finish recovery](git-safety.md#at-session-end) before using host Git.

An agent can't make or change worktree entries, but it can move branches, so treat the branches shown as untrusted.

<details>
<summary>Output limits and scripting</summary>

Control characters are escaped as `\t`, `\n`, `\x1b` and so on, so a path or branch can't add a field or line. Pen stops after 1,000 linked entries with a warning on stderr and exits 0. If it can't list `.git/worktrees`, it prints the main checkout, explains the failure and exits 1.

The command refuses outside a repo and in a worktree of a bare repo. To run a program named `worktree` in the sandbox, use `pen run worktree`.

</details>

## Remove a worktree

```text
pen worktree remove <path> [--force]
```

Run from the main checkout or any linked worktree, including the one being removed. Exit that worktree's sessions first. Pen briefly pauses `--docker` sessions in the repo's other checkouts for the Git call, then lets them continue.

Without `--force`, Git refuses changes or untracked files. **Ignored files are deleted either way.** `--force` also discards uncommitted changes and untracked files. Review and save anything you need first. The branch stays.

Pen also removes that checkout's Docker-in-Docker volume and project approvals. The repo's shared sandbox home stays, including logins. Plain `git worktree remove` leaves Pen's Docker data behind. Use `pen clean` only when you want to reset the home and Docker data for the **whole repo**.

For a `prunable` worktree whose directory is already gone, Pen removes just that worktree's Git entry and its Pen data. It never runs `git worktree prune`, which could also remove entries for worktrees on unmounted drives.

Pen refuses to remove the main checkout, a symlink to a worktree, or a worktree containing another checkout of the repo, the repo's Git directory or a directory a sandbox writes. It also refuses a worktree inside a directory another repo's sandbox writes. If an entry was changed or is ambiguous, Pen refuses rather than risk removing a different directory. After every `--docker` session ends, use `git worktree repair` or, for gone worktrees, `git worktree prune` as advised.

<details>
<summary>Removal failures and unusual paths</summary>

Pen requires the worktree's entry to name its path exactly as Git writes it, with no symlink or alternate spelling that could redirect deletion. It refuses if any entry's `gitdir` isn't valid UTF-8, or has a relative path that can't be resolved, including missing directories and dangling links. This can prevent removal when the directory is gone and the repo uses `worktree.useRelativePaths`. Pen creates worktrees with absolute paths. See [Git's worktree path checks](git-safety.md#worktree-path-checks) for the matching rules.

If Git deletes the entry but leaves part of the directory, Pen tries to remove what's left before unpausing `--docker` sessions, without following symlinks. This fallback refuses `/`, resolved paths with fewer than three components, a home directory or an ancestor of one, and mount points. For example, `/srv/wt` is too short. So is `/tmp/wt` on Linux, though it resolves to `/private/tmp/wt` on macOS. Pen reports anything left for you to remove and exits 1. It also reports failures to remove Docker data or approvals.

If you remove the worktree your shell is in, Pen reminds you to `cd` out. Other sessions end normally. A main-checkout `--docker` session may report that it didn't restore files from the removed worktree's entry because the directory is gone. That's expected and produces no quarantine or warning.

</details>

## Pausing and recovery

While Pen adds or removes a worktree, every `--docker` session in the repo is paused, including containers inside its Docker-in-Docker. Agents resume where they were, though network connections can time out. Pen refuses if a `--docker` session is starting or ending, or Docker can't pause it, and, before pausing anything, while a `--docker` session in another project serves the repo, such as one in a folder of clones holding it, which it can't pause. A `--docker` session starting in such a folder waits for `pen worktree add` or `remove` to finish before it saves what it checks the repo against. In a bare repo's worktrees, which Pen tells apart by their own folders, it doesn't wait for one run in a sibling worktree. Rootless Docker needs cgroup v2 for pausing. If pausing isn't available, exit the `--docker` sessions first. Sessions without `--docker` run on throughout.

If Pen exits while sessions are paused, `pen ps` marks them `(paused)`. The next session, `pen sign`, `pen clean`, `pen allow` or `pen deny` in the repo unpauses them. Don't remove session records by hand: a `--docker` session's may hold the protected files needed for recovery. See [the checks in detail](git-safety.md#while-pen-manages-worktrees).
