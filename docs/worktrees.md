# Worktrees

Use linked worktrees when two agents need to edit the same files on different branches. Each agent gets its own checkout. Both share Git history, refs, and the repo's sandbox home.

From the main checkout of `myrepo`, create a sibling worktree and start an agent there.

```sh
pen worktree add ../myrepo-feature -b feature
cd ../myrepo-feature
pen claude
```

Run `pen worktree list` in another host terminal in the repo to see which checkouts have active sessions.

When you're done, exit the agent and any attached shells. Save anything you need, **including ignored files**. From the feature worktree, return to the main checkout and remove the worktree.

```sh
cd ../myrepo
pen worktree remove ../myrepo-feature
```

The branch stays. Pen deletes the checkout, its Docker-in-Docker data, and its project approvals.

[Create](#create-a-worktree) · [List](#list-worktrees) · [Remove](#remove-a-worktree) · [Pausing and recovery](#pausing-and-recovery)

## Why Pen has worktree commands

Use `pen worktree` while agents run, even if your user or project config has errors. The commands manage ordinary Git worktrees.

| Command | What Pen adds |
|---|---|
| `list` | Shows session state and reads Git files directly, so it works during `--docker` sessions |
| `add` | Checks the destination and checks out files with hooks, filters, submodules, and fetching disabled |
| `remove` | Verifies the exact worktree path before deletion and cleans up the checkout's Docker volume and approvals |

Plain `git worktree` commands work when no `--docker` session is running in the repo. Plain removal leaves Pen's data behind.

**During a `--docker` session, keep host Git out of every checkout**, including IDE integrations and Git-aware prompts. Containers can change Git config and hooks. `pen worktree add` and `remove` pause those sessions, compare protected files with saved copies, and [check for hazards](git-safety.md#while-pen-manages-worktrees) before calling Git. Other sessions continue running.

## What worktrees share

| State | Scope |
|---|---|
| Files being edited | Separate checkout per worktree |
| Git objects, refs, and history | Shared across the repo |
| Agent logins, settings, and home caches | One [sandbox home](configuration.md#sandbox-home) for the repo |
| Tool images | Reused across projects selecting the same tools |
| `.pen/` settings | Each checkout has its own files |
| Project approvals | Stored per checkout, with [matching approvals reused](configuration.md#approving-project-settings) automatically |
| Local `pen allow` and `pen deny` updates | That checkout's sessions, or all projects with `--global` |
| Docker-in-Docker daemon, images, and volumes | Separate per checkout, with one `--docker` session at a time in each |

Worktrees of bare repos are unsupported. Always use the same path to start Pen in a repo. [Path aliases can produce separate session records](git-safety.md#while-a-session-runs).

## Sessions in a linked worktree

In a linked worktree, the agent can commit, branch, tag, rebase, stash, and bisect. Check where a branch points before you use it on the host.

The Git filter keeps config and hooks inside the Git directory read-only, along with the main checkout's state, other worktrees' entries, and the current worktree's `.git` file. Add, move, remove, or prune worktrees on the host.

If you add a worktree on the host, agents already running in other checkouts have read-only access to its Git entry. For a workspace spanning several repos, see [linked worktrees of repos outside the project](sessions.md#linked-worktrees-of-repos-outside-the-project).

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

The branch column shows `(detached)` for a detached checkout and `(unknown)` if Pen can't read `HEAD`. An agent can move a branch, so verify the commit before using it.

An `idle` worktree can still have an abandoned session. If `pen ps` shows `(pen exited)`, run `pen true` in that worktree to [finish recovery](git-safety.md#at-session-end) before using host Git.

<details>
<summary>Output limits and scripting</summary>

Control characters are escaped as `\t`, `\n`, `\x1b`, and so on, so a path or branch can't add a field or line. Pen stops after 1,000 linked entries with a warning on stderr and exits 0. If it can't list `.git/worktrees`, it prints the main checkout, explains the failure, and exits 1.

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

Pen refuses to remove the main checkout, a symlink to a worktree, or a worktree containing another checkout of the repo, the repo's Git directory, or a directory a sandbox writes. It also refuses a worktree inside a directory another repo's sandbox writes. If an entry was changed or is ambiguous, Pen refuses rather than risk removing a different directory. After every `--docker` session ends, use `git worktree repair` or, for gone worktrees, `git worktree prune` as advised.

<details>
<summary>Removal failures and unusual paths</summary>

Pen requires the worktree's entry to name its path exactly as Git writes it, with no symlink or alternate spelling that could redirect deletion. It refuses if any entry's `gitdir` isn't valid UTF-8, or has a relative path that can't be resolved, including missing directories and dangling links. This can prevent removal when the directory is gone and the repo uses `worktree.useRelativePaths`. Pen creates worktrees with absolute paths. See [Git's worktree path checks](git-safety.md#worktree-path-checks) for the matching rules.

If Git deletes the entry but leaves part of the directory, Pen tries to remove what's left before unpausing `--docker` sessions, without following symlinks. This fallback refuses `/`, resolved paths with fewer than three components, a home directory or an ancestor of one, and mount points. For example, `/srv/wt` is too short. So is `/tmp/wt` on Linux, though it resolves to `/private/tmp/wt` on macOS. Pen reports anything left for you to remove and exits 1. It also reports failures to remove Docker data or approvals.

If you remove the worktree your shell is in, Pen reminds you to `cd` out. Other sessions end normally. A main-checkout `--docker` session may report that it didn't restore files from the removed worktree's entry because the directory is gone. That's expected and produces no quarantine or warning.

</details>

## Pausing and recovery

Pausing includes the Docker-in-Docker daemon and its containers. Agents resume where they left off, though network connections can time out. Rootless Docker needs cgroup v2 for pausing.

If a `--docker` session is starting or ending, wait and retry. End the session first if Docker can't pause it or if it belongs to another project that includes this repo, such as a parent folder of clones. A new `--docker` session in that folder waits for the worktree command to finish.

If Pen exits while sessions are paused, `pen ps` marks them `(paused)`. Run `pen true` in the repo to resume them. Starting a session or running `pen sign`, `pen clean`, `pen allow`, or `pen deny` also resumes them. Keep the session records because they may hold the only good copies of protected files. See [the checks in detail](git-safety.md#while-pen-manages-worktrees).
