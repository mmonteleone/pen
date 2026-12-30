# Running Pen in herdr

[herdr](https://herdr.dev) runs agents in terminal panes with a state sidebar. These notes come from tests with herdr 0.9.5 on macOS with OrbStack.

## Set up herdr

If you use `--docker`, remove the sidebar's ahead/behind count in `~/.config/herdr/config.toml`:

```toml
[ui.sidebar.spaces]
rows = [["state_icon", "workspace"], ["branch"]]
```

The count runs `git rev-list` on the host whenever refs change, including after an agent commits. [Keep host Git out of the repo during `--docker` sessions](limitations.md#git-during-and-after-a-session). The branch row reads `.git` directly. With these rows, herdr ran no Git commands in our tests.

## Start an agent

```sh
HERDR_AGENT=claude pen claude    # or codex, opencode, pi
```

The hint lets herdr recognize the agent behind the foreground `pen` process. It may still show the agent as idle. We haven't checked detection of working, blocked, and done states. Inspect it with `herdr agent get <pane>` and `herdr agent explain <pane>`.

`herdr agent start --kind claude` types `claude` into the shell, so the agent runs on the host, outside Pen. To route it through Pen, define a host shell function:

```sh
claude() { HERDR_AGENT=claude command pen claude "$@"; }
```

Without the hint, herdr times out while the session keeps running.

## Attach panes to a session

Run [`pen attach`](sessions.md#attaching-to-a-running-session) from the project in a new pane. You'll share the agent's files, network rules, and any Docker-in-Docker daemon.

When you split a pane running Pen, herdr opens the new pane in `~/.local/state/pen`, outside the project. Use `pen ps` to find the session ID, then run `pen attach --session <id>`. You can also set herdr's `--cwd` to the project when splitting.

Exit attached shells before closing their panes. When you close a pane, herdr sends `pen attach` a hangup and kills it about a second later. Pen forwards the hangup to the shell. A command that ignores it can keep the session open after the agent exits.

## Exit the agent before closing its pane

When you close the agent pane or stop herdr, it sends a hangup and kills `pen` about a second later. That can interrupt cleanup and hide warnings. Exit the agent and attached shells normally so you can read them.

If you already closed the pane, check `pen ps` for `(pen exited)`. The proxy may still be running, and the project may contain repos the agent created.

1. Exit any remaining attached shells with `exit`. The last one runs cleanup and displays warnings in its pane. Closing that pane can interrupt cleanup again.
2. Run `pen true` in the project before using host Git. It finishes any remaining cleanup once all shells have exited.
3. Look for `….pen-quarantine` files in the project and, after a `--docker` session, in its Git directory too. Pen doesn't repeat quarantine notices.

## Other notes

- You can run one pane per worktree. During `--docker` sessions, use [Pen's worktree commands](worktrees.md) because herdr's worktree actions run host Git directly.
- Detaching (`ctrl+b q`) or closing the attached terminal leaves sessions running. Reattaching finds them again.
- A stopped agent can leave bracketed-paste mode on and garble what herdr types next. Run `reset` in that pane.

## Keep herdr's socket out of the sandbox

herdr's API can run host commands. Pen doesn't pass `HERDR_SOCKET_PATH`, `HERDR_BIN_PATH`, or `SSH_AUTH_SOCK` into the sandbox, and our test session had no `HERDR_*` variables or `~/.config/herdr`. Don't add these variables to `[env]` or put herdr's config directory inside the mounted project. herdr's agent integrations aren't needed for state tracking, so leave them out of the [files you share with sandboxes](sandbox-home.md#where-its-files-come-from).
