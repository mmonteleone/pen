# Command reference

Put Pen options before the program name. In `pen --tool go claude --help`, Pen installs Go and Claude prints its help. Run `pen --help` or `pen <subcommand> --help` for usage in the terminal.

[Options](#options) · [Output and exit codes](#output) · [Shell completion](#shell-completion) · [Upgrading and cleaning up](#upgrading-and-cleaning-up)

## Commands

| Command | What it does |
|---|---|
| `pen [options] [command…]` | Open a shell or run a program in the sandbox |
| `pen run [options] [--] <command…>` | Run a program explicitly, including one named like a Pen subcommand |
| `pen attach [--session <id>] [<command…>]` | Open a shell or run a program in a [running session](sessions.md#attaching-to-a-running-session) |
| `pen ps`, `pen ls`, `pen list` | List sessions, ports, tools, and egress across projects. Show pauses, attached shells, exited host processes, and pending checks |
| `pen home` | Print the path of this repo's [sandbox home](configuration.md#sandbox-home) on the host and warn about Git repos in it |
| `pen worktree list`, `pen worktree ls` | Show the branch and session state of [each checkout](worktrees.md#list-worktrees) |
| `pen worktree add <path> [-b <branch> \| --detach] [<commit-ish>]` | [Create a linked worktree](worktrees.md#create-a-worktree) while agents run |
| `pen worktree remove <path> [--force]`, `pen worktree rm` | [Delete a linked checkout](worktrees.md#remove-a-worktree), including ignored files, its Docker volume, and its approvals |
| `pen tools` | List available tools, agents, and their default versions |
| `pen init` | Create a project config from a template and detected settings |
| `pen allow` | List domains blocked in the last seven days that are still restricted |
| `pen allow --defaults` | List the built-in allowed domains |
| `pen allow <domain…> [--global]` | Save and apply allow rules |
| `pen deny` | List denied domains and affected allow rules |
| `pen deny <domain…> [--global]` | Save and apply deny rules |
| `pen watch [--all] [--no-ask] [--no-notify] [--verbose]` | [Approve blocked requests](network.md#decide-while-the-agent-waits) as they happen, and show each request the proxy refuses, can't reach or held |
| `pen trust`, `pen trust --list`, `pen trust --yes` | Review or approve requested project settings |
| `pen sign [<base>]` | [Sign unpushed commits](sessions.md#commit-signing) with your host key |
| `pen completion bash`, `zsh`, `fish` | Print a [Tab completion](#shell-completion) script for that shell |
| `pen upgrade [--no-cache]` | Rebuild the base, agent, and tool images, pull a newer Docker-in-Docker image, and pull [Pen's proxy image](sessions.md#the-proxys-image) if it's missing |
| `pen clean [--stale]` | [Reset the shared home and Docker data](#clean-up) for this repo or clear stale state across projects |

`pen worktree add` and `pen worktree remove` [pause the repo's `--docker` sessions](worktrees.md#pausing-and-recovery). Other sessions keep running.

## Options

| Option | Short | Effect |
|---|---|---|
| `--docker` | `-d` | Start a [privileged Docker daemon](sessions.md#docker-in-docker) for the session |
| `--port <port>` | `-p` | Forward a port to localhost for the session. Repeat for more ports |
| `--tool <name[:version]>` | `-t` | Add a tool or agent for the session. Repeat for more tools |
| `--global` | `-g` | Apply `allow` or `deny` across projects |
| `--all` | | Watch every project's running sessions with `watch` |
| `--no-ask` | | Only show decisions with `watch`, without asking |
| `--no-notify` | | Don't ring the bell or notify when `watch` asks |
| `--verbose` | | Also show each request a rule lets through with `watch` |
| `--yes` | `-y` | Approve all pending `trust` requests without prompting |
| `--no-header` | | Omit the header from `ps` or `worktree list` |
| `--session <id>` | | Choose a session for `attach` by its `pen ps` ID |
| `--help` | `-h` | Show usage |
| `--version` | | Print the installed Pen version |

Write short options separately, as in `pen -d -p 5173 claude`.

## Output

For scripts, read tables, listings, paths, and help from stdout. Pen sends prompts, hints, diagnostics, and the `pen clean --stale` preview to stderr. An empty listing leaves stdout empty.

`pen ps` and `pen worktree list` align columns with spaces on a terminal and use tabs when piped or redirected. Both escape control characters. Pass `--no-header` to omit the uppercase header row.

| Message on stderr | Meaning |
|---|---|
| `pen: error:` | The command failed |
| `pen: warning:` | The command encountered a risk or skipped something |
| `pen: ask:` | A question to answer with a line, from `pen watch` |
| `pen:` | Informational note |
| Indented `hint:` | Suggested next step |

Sessions and `pen attach` return the program's exit status. Pen's own commands exit 0 on success, 2 for usage errors, and 1 for other failures. `pen clean --stale` warns for each skipped project and exits 1 if it skipped any.

Headings (table headers, listing titles, and help sections) are in capitals. On a terminal, Pen also colors them and message labels. It never colors output sent to a file or another program. Set `NO_COLOR` to any non-empty value, or `TERM=dumb`, to turn color off.

## Shell completion

`pen completion bash`, `pen completion zsh` and `pen completion fish` print a script that makes Tab complete Pen's words. Turn it on with one line in your shell's startup file, then open a new shell:

| Shell | File | Line |
|---|---|---|
| bash | `~/.bashrc` (`~/.bash_profile` on macOS) | `source /dev/stdin <<< "$(pen completion bash)"` |
| zsh | `~/.zshrc`, after `compinit` | `source <(pen completion zsh)` |
| fish | `~/.config/fish/config.fish` | `pen completion fish \| source` |

Pen doesn't edit your startup files. Homebrew packages aren't available yet.

Tab completes subcommands, options, the agents and tools you can name, session IDs for `pen attach --session`, and the linked worktrees of this repo for `pen worktree remove`. zsh and fish show a description beside each. Options appear once you type `-`.

After the name of the command to run, Tab completes file names only. Many programs' own completion runs the program, which here would be on the host, outside the sandbox, and the agent can write the files it reads. For example, completing `make` targets runs `make` against a Makefile the agent can change.

Pen offers only candidates made of letters, digits and `_ . / @ % + , : = -`, since the shells insert them unquoted. A name with combining accents (decomposed form) isn't offered either. A worktree whose path needs quoting, such as one with a space, isn't offered, but file name completion still reaches it. Session IDs come from files without asking whether Pen is still running, so a session whose Pen was killed may still be offered, and `pen attach` then says it isn't running.

In macOS's bash 3.2, Tab also gives file names where Pen has nothing to offer. Newer bash, zsh and fish give none.

zsh's default Tab binding, `expand-or-complete`, itself expands a `$(…)` you've typed when you press Tab, for any command. Pen can't change that.

## Upgrading and cleaning up

### Update Pen itself

End sessions before updating. The new CLI may be unable to update older sessions' network rules. In that case, `pen allow` and `pen deny` report `its proxy.json is missing or damaged`.

- **Source install** — Run `git pull` and `cli/install.sh` from the Pen checkout.
- **Release binary** — Download the new archive from [Releases](https://github.com/mmonteleone/pen/releases) and replace `pen`.

The next session rebuilds the base image if its bundled files changed and pulls any missing release proxy image.

<details>
<summary>Upgrading from builds that stored homes in Docker volumes</summary>

Older builds stored sandbox homes and NuGet caches in Docker volumes (`<key>_home` and `<key>_nuget`). Pen now creates [host directories](configuration.md) and doesn't migrate those volumes. You'll need to log in again, but the home seed still supplies your shared settings. Preserve any old transcripts or settings you need before `pen clean`, which removes the old volumes along with current sandbox data.

</details>

### Update agents and tools

Run `pen upgrade` to refresh agents set to `latest`. Exact pins, logins, configuration, and the CLI version stay unchanged. Use `pen upgrade --no-cache` to bypass the build cache.

Pen rebuilds the base image, tools and agents from your config, and the current project's approved tools and Dockerfile. Other combinations rebuild on their next use. It also pulls a newer Docker-in-Docker image and any missing release proxy image.

### Clean up

`pen clean` and `pen clean --stale` show what they'll remove and ask before deleting sandbox data or old images.

| Command | Removes |
|---|---|
| `pen clean` | This repo's [sandbox home](configuration.md#sandbox-home), including agent logins and shell history, plus the Docker-in-Docker data of its main checkout and every worktree, and any temp volumes left by earlier `--docker` sessions |
| `pen clean --stale` | Sandbox homes, volumes, approvals, logs, and project images left by moved or deleted projects, plus tool images built on an older base |
| Delete `~/.cache/pen/nuget` by hand | The NuGet cache every repo's sandbox shares, to reset it. Do it while no session runs |

`pen clean` keeps project files, personal config, project approvals, blocked-domain logs, and the shared NuGet cache. It refuses while `pen sign` or a session is active in any worktree. Sessions in other projects that include this repo must also end, even if the host `pen` process died.

Before running `pen clean --stale`, mount any external drives that hold projects, since a missing mount looks like a deleted project. Pen lists state it can't identify so you can review it manually.

#### Projects with an unfinished session

`pen clean --stale` skips a moved or deleted project whose session hasn't ended, because a `--docker` session's saved copies of protected Git files may be the only good ones. **Keep its session files until you've recovered those copies.**

1. Exit the agent if it's still running.
2. If possible, restore the project to its recorded path and run `pen clean` there to finish recovery. Decline the cleanup prompt if you want to keep the sandbox.
3. If you can't put the project back, use the paths Pen prints to save any protected copies and compare them with the project's Git files. Then follow the printed cleanup steps. This manual path skips a `--docker` session's Git check.

If Pen reports an unreadable session, check its permissions and retry.
