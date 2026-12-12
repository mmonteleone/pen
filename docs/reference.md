# Reference

Commands, options and output conventions, plus upgrading and cleaning up. Run `pen --help` or `pen <subcommand> --help` for the same details in the terminal.

- [Commands](#commands) and [options](#options)
- [Output](#output)
- [Upgrading and cleaning up](#upgrading-and-cleaning-up)

## Commands

| Command | What it does |
|---|---|
| `pen [options] [command…]` | Open a shell or run a program in the sandbox |
| `pen run [options] [--] <command…>` | Run a program explicitly, including one named like a Pen subcommand |
| `pen attach [--session <id>] [<command…>]` | Open a shell or run a program in a [running session](sessions.md#attaching-to-a-running-session) |
| `pen ps`, `pen ls`, `pen list` | List sessions, ports, tools and egress mode across projects, marking paused sessions, those whose Pen has exited (`(pen exited)`) and those with attached shells, and warn of a session whose end couldn't check all of its project |
| `pen home` | Print the path of this repo's [sandbox home](configuration.md#sandbox-home) on the host and warn about Git repos in it |
| `pen worktree list`, `pen worktree ls` | List this repo's main checkout and [worktrees](sessions.md#worktrees), with each one's branch and whether a session runs there |
| `pen worktree add <path> [-b <branch> \| --detach] [<commit-ish>]` | Create a linked [worktree](sessions.md#worktrees), pausing the repo's `--docker` sessions for the Git calls |
| `pen worktree remove <path> [--force]`, `pen worktree rm` | Remove a linked [worktree](sessions.md#worktrees) and its Docker-in-Docker volume and approvals, pausing the repo's `--docker` sessions for the Git call |
| `pen tools` | List available tools, agents and their default versions |
| `pen init` | Create a project config from a template and detected settings |
| `pen allow` | List domains blocked in the last seven days that are still restricted |
| `pen allow --defaults` | List the built-in allowed domains |
| `pen allow <domain…> [--global]` | Save and apply allow rules |
| `pen deny` | List denied domains and affected allow rules |
| `pen deny <domain…> [--global]` | Save and apply deny rules |
| `pen trust`, `pen trust --list`, `pen trust --yes` | Review or approve requested project settings |
| `pen sign [<base>]` | Sign unpushed commits with your host key |
| `pen upgrade [--no-cache]` | Rebuild the base, agent and tool images, pull a newer Docker-in-Docker image, and pull [Pen's proxy image](sessions.md#the-proxys-image) if it's missing |
| `pen clean [--stale]` | Reset this sandbox or clear stale state across projects |

## Options

| Option | Short | Applies to |
|---|---|---|
| `--docker` | `-d` | Sessions |
| `--port <port>` | `-p` | Sessions, repeatable |
| `--tool <name[:version]>` | `-t` | Sessions, repeatable |
| `--global` | `-g` | `allow`, `deny` |
| `--yes` | `-y` | `trust` |
| `--no-header` | | `ps`, `worktree list` |
| `--session <id>` | | `attach` |

Write short options separately, as in `pen -d -p 5173 claude`.

## Output

Pen writes data to stdout: tables, listings, paths and help. The exception is the listing `pen clean --stale` shows before it asks to remove anything, which goes to stderr with the prompt. Errors, warnings, notes, hints and prompts go to stderr. When there's nothing to list, Pen says so on stderr and leaves stdout empty, so scripts can read stdout alone.

Messages on stderr start with `pen:`. `pen: error:` means the command didn't do what you asked. `pen: warning:` means it did, but there's a risk you should know about. Other `pen:` lines are notes. Lines indented under a message give its details, and an indented line starting with `hint:` suggests what to run next.

`pen ps` and `pen worktree list` print tables that start with an uppercase header row. On a terminal they align their columns with spaces. When their output goes to a file or another program they separate fields with tabs instead, so each line splits cleanly. Either way they escape control characters in paths, branches and commands. Pass `--no-header` to either command to leave out the header row. Nothing else changes.

Pen exits 0 when the command did what you asked, 2 for a usage error and 1 for other failures. `pen clean --stale` warns about each project it skips and exits 1 if it skipped any. A session exits with its command's exit status, and `pen attach` with its command's.

Headings (table headers, listing titles and help sections) are in capitals. On a terminal, Pen also colors them and message labels. It never colors output sent to a file or another program. Set `NO_COLOR` to any non-empty value, or `TERM=dumb`, to turn color off.

## Upgrading and cleaning up

### Update Pen itself

From a source checkout, run `git pull` and `cli/install.sh`. If you installed a release binary, download the new archive from [Releases](https://github.com/mmonteleone/pen/releases) and replace `pen`. Once Homebrew packages are available, use `brew upgrade pen` for a Homebrew installation. If the bundled base image files changed, the next session rebuilds the image. If the new Pen uses a different proxy image, the next session pulls it when Docker doesn't have it. End sessions an older Pen started before updating: the new Pen can't update their egress live, and `pen allow <domain>` and `pen deny <domain>` report `its proxy.json is missing or damaged` for them.

<details>
<summary>Upgrading from builds that stored homes in Docker volumes</summary>

Older builds stored sandbox homes and NuGet caches in Docker volumes (`<key>_home` and `<key>_nuget`). Pen now creates [host directories](configuration.md) and doesn't migrate those volumes. You'll need to log in again, but the home seed still supplies your shared settings. Preserve any old transcripts or settings you need before `pen clean`, which removes the old volumes along with current sandbox data.

</details>

### Update agents and tools

Run `pen upgrade` to rebuild the base image and pull a newer Docker-in-Docker image. It also pulls the proxy image this Pen uses if Docker doesn't have it. It rebuilds the tools and agents from your config and from the current project's approved tools and Dockerfile. Other combinations rebuild on their next use. Agents set to `latest` refresh, and exact pins stay pinned. Use `pen upgrade --no-cache` to bypass the build cache. Logins, config and the Pen CLI version stay as they were.

### Clean up

`pen clean` and `pen clean --stale` show what they'll remove and ask before deleting sandbox data or old images.

| Command | Removes |
|---|---|
| `pen clean` | This repo's [sandbox home](configuration.md#sandbox-home), including agent logins and shell history, plus the Docker-in-Docker data of its main checkout and every worktree, and any temp volumes left by earlier `--docker` sessions |
| `pen clean --stale` | Sandbox homes, volumes, approvals, logs and project images left by moved or deleted projects, plus tool images built on an older base |
| Delete `~/.cache/pen/nuget` by hand | The NuGet cache every repo's sandbox shares, to reset it. Do it while no session runs |

`pen clean` keeps project files, personal config, project approvals, blocked-domain logs and the shared NuGet cache. It applies across worktrees and refuses to run while a session or `pen sign` is active in the repo, or while a session of another project that holds or serves the repo hasn't ended, even once that session's Pen was killed.

Before running `pen clean --stale`, mount any external drives that hold projects, since a missing mount looks like a deleted project. Pen lists state it can't identify so you can review it manually.

#### Projects with an unfinished session

`pen clean --stale` skips a moved or deleted project whose session hasn't ended, because a `--docker` session's saved copies of protected Git files may be the only good ones. **Keep its session files until you've recovered those copies.**

1. Exit the agent if it's still running.
2. If possible, restore the project to its recorded path and run `pen clean` there to finish recovery. Decline the cleanup prompt if you want to keep the sandbox.
3. If you can't put the project back, use the paths Pen prints to save any protected copies and compare them with the project's Git files. Then follow the printed cleanup steps. This manual path skips a `--docker` session's Git check.

If Pen reports an unreadable session, check its permissions and retry.
