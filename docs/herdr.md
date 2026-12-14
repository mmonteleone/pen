# Running Pen in herdr

[herdr](https://herdr.dev) runs agents in terminal panes with a state sidebar. These notes come from tests with herdr 0.9.5 on macOS with OrbStack.

## Set up herdr

If you use `--docker`, remove the sidebar's ahead/behind count in `~/.config/herdr/config.toml`:

```toml
[ui.sidebar.spaces]
rows = [["state_icon", "workspace"], ["branch"]]
```

The count runs host `git rev-list` when refs change, including after agent commits. That's fine beside sessions without `--docker`, whose proxy keeps the agent from writing anything host Git would run, but while a `--docker` session runs in the repo [`.git` is untrusted](limitations.md#git-during-and-after-a-session). With these rows, no Git ran in our tests. You can keep the branch name because herdr reads it directly from `.git`.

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

## Exit the agent before closing its pane

**Exit the agent before closing its pane or stopping herdr.** herdr sends a hangup, then kills `pen` about a second later. Pen may not finish ending the session in that second: session files and the proxy can remain, along with a repo the agent made in the project that the session's end would have moved aside. The warnings disappear with the pane, but `pen ps` lists the session marked `(pen exited)`, with how to end it.

If this happens, run `pen true` in the project before any host Git to finish cleanup. Look for `….pen-quarantine` files in the project, and after a `--docker` session in the Git directory too, because Pen doesn't repeat quarantine notices.

With [attached shells](sessions.md#attaching-to-a-running-session) in other panes, closing the session's pane stops only the agent, and herdr then kills its Pen. The attached shells keep running, and `pen true` leaves the session alone until they exit. Exit the last one with `exit` rather than closing its pane: it then ends the session and shows the warnings in its pane. Closing that last pane cuts its teardown short too, so run `pen true` and look for quarantine files as above.

## Attach panes to a session

Open more panes in a running session's sandbox with `pen attach`, from the project or with `--session <id>` from `pen ps` anywhere else. Each pane gets a shell beside the agent, with the same files, network, and Docker daemon.

Splitting a pane that's running Pen opens the new pane in `~/.local/state/pen`, which isn't in any project, so `pen attach` there finds no session. Run `pen attach --session <id>`, or split with herdr's `--cwd` set to the project.

Closing an attached pane sends `pen attach` a hangup, which it passes on to the shell, then kills it about a second later. A shell or command that ignores the hangup keeps running in the session, and holds the session open after its agent exits. Exit attached shells before closing their panes.

## Other notes

- Multiple panes work, including one per worktree. Use [`pen worktree add` and `pen worktree remove`](worktrees.md) to manage them while sessions run. herdr's own worktree actions run plain host Git, which is fine beside sessions without `--docker`: while a `--docker` session runs in the repo, use Pen's commands, which pause it.
- Detaching (`ctrl+b q`) or closing the attached terminal leaves sessions running. Reattaching finds them again.
- A stopped agent can leave bracketed-paste mode on and garble what herdr types next. Run `reset` in that pane.

## Keep herdr's socket out of the sandbox

herdr's API can run host commands. Pen doesn't pass `HERDR_SOCKET_PATH`, `HERDR_BIN_PATH`, or `SSH_AUTH_SOCK` into the sandbox, and our test session had no `HERDR_*` variables or `~/.config/herdr`. Don't add these variables to `[env]` or put herdr's config directory inside the mounted project. herdr's agent integrations aren't needed for state tracking, so leave them out of the [home seed](configuration.md#agent-config-the-home-seed).
