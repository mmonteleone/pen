# Using Pen

Start here for day-to-day use. For installation, see the [README](../README.md#get-started); for sandbox boundaries, read the [limitations](limitations.md).

- [Running a session](#running-a-session)
- [Git in the sandbox](#git-in-the-sandbox)
- [Network](#network)
- [Configuration](#configuration): [logins](#logins-and-api-keys), [GitHub](#github), [agent settings](#agent-config-the-home-seed), [sandbox home](#sandbox-home), [project settings](#project-settings), [file hiding](#hiding-files-from-the-agent)
- [Tools](#tools)
- [Dev servers](#dev-servers)
- [Docker-in-Docker](#docker-in-docker)
- [Upgrading and cleaning up](#upgrading-and-cleaning-up)
- [Commands](#commands)
- [Differences from running on the host](#differences-from-running-on-the-host)

## Running a session

Run Pen from your project root. No `.pen/` config or Dockerfile is required:

```sh
pen claude                  # or: pen codex, pen opencode, pen pi
pen                         # interactive shell
pen run npm ci              # run one command
pen ps                      # list sessions across projects (from the host)
```

The first session builds the sandbox image and installs the agent you named. Log in inside the sandbox when prompted. Logins, settings and caches persist per repo, including across linked worktrees. A plain `pen` opens bash, zsh or fish to match your host's `$SHELL`, falling back to bash.

**Project files are live and agents run with permission prompts off.** Keep host Git, IDE Git integrations and Git-aware prompts out of the checkout and all its worktrees until every session ends. See [what Pen protects](limitations.md#while-a-session-runs).

Ctrl-C goes to the program inside the sandbox. When the program exits, Pen ends the session and reports blocked domains and Git warnings. Read the warnings before you review files or commits on the host.

### Options and arguments

- Put Pen's options before the program name. Pen passes everything after that name to the program, so `pen --tool go claude --help` shows Claude's help.
- Use `pen run` when a program shares a name with a Pen subcommand, such as `pen run clean`. Options can follow `run`, as in `pen run --docker claude`.
- Use `pen run --` before a program name that begins with a dash.

## Git in the sandbox

Agents can fetch, commit, branch, merge and rebase. Pen mounts Git config and hooks read-only, so set up remotes, hooks, worktrees and submodules on the host between sessions. That includes commands such as `git remote add` and hook installers. `pen worktree add` and `pen worktree remove` can create and remove worktrees while sessions run, pausing them for their Git calls.

When all sessions in the repo have ended:

1. Read Pen's warnings.
2. Review the changes and commits on the host.
3. Optionally run [`pen sign`](#commit-signing).
4. Push from the host.

If Pen was killed, run `pen true` from that checkout to finish recovery before using host Git. If Pen reports a cleanup or check failure, follow its recovery advice. See [session-end checks and recovery](git-safety.md#at-session-end).

### Commit signing

After all sessions end, sign the agent's unpushed commits with your host signing key:

```sh
pen sign
git push
```

`pen sign` signs commits since the current branch's upstream, or since `origin/HEAD` if there's no upstream. Use `pen sign <base>` to choose the base. Pen keeps trees, authors and messages, but recreated commits get new hashes. It refuses to rewrite commits already on a remote branch, or to run from a detached HEAD.

For SSH signing, set `gpg.ssh.allowedSignersFile` in your global Git config to a file outside the repo, using an absolute path or `~/…`. Pen verifies the signatures it creates with your global Git settings. If it can't verify them, it may sign those commits again on the next run.

### Worktrees

Create linked worktrees with `pen worktree add`, then start an agent from each checkout, and remove each with `pen worktree remove` once you're done with it:

```sh
pen worktree add ../myrepo-feature -b feature
cd ../myrepo-feature
pen claude
cd ../myrepo
pen worktree remove ../myrepo-feature
```

`pen worktree add <path> [-b <branch> | --detach] [<commit-ish>]` works like `git worktree add` and runs at any time, from the main checkout or any worktree. It pauses the repo's running sessions for its Git calls (see [Git precautions](git-safety.md#while-a-session-runs)), checks that the files they protect still match the copies the sessions saved (except those in the `.git/worktrees` entry of a worktree removed since), and checks the repo's `.git` for a `commondir` file, repos where Git keeps none, and files that make a shell prompt or Git run code. It refuses if it has to move anything aside, but doesn't check `config.worktree` files. Plain `git worktree add` still works only between sessions.

- Put worktrees beside the repo, as `../<repo>-<branch>`. Pen refuses a path inside a Git working tree, the repo's own included, or inside a directory a sandbox writes (another project, or Pen's state and caches).
- Pen doesn't set up tracking, even for a branch made from a remote one. Once the sessions have ended, run `git branch --set-upstream-to`.
- Filters, LFS and submodules are off for the checkout, so LFS files stay pointers. Run `git lfs pull` in a session there if you need them. A partial (blobless) clone that lacks the objects can't be checked out this way, since Pen's host Git never fetches.
- The checkout comes from refs an agent may have moved, so review it like any agent's work.
- If Git fails after making the entry, Pen says so and leaves the half-made worktree for `pen worktree remove --force <path>`.

`pen worktree remove <path> [--force]` works like `git worktree remove` and also runs at any time, from the main checkout or any worktree, the one it removes included. It refuses while a session runs in that worktree, and otherwise pauses the repo's running sessions for its Git call, as `pen worktree add` does. Before Git runs, it checks that the files the sessions protect still match their saved copies (except those in the `.git/worktrees` entry of a worktree removed since), and checks the worktree as a session's end would: its tree for repos, and the repo's `.git` for a `commondir` file, repos where Git keeps none, and files that make a shell prompt or Git run code. It refuses if it has to move anything aside. Filter drivers and hooks named in the config of the main checkout or of the worktree are off for Git's call, including the `git status` Git runs in the worktree to check it has no changes. Plain `git worktree remove` still works only between sessions.

- Without `--force`, Git refuses a worktree with changes or untracked files, as usual. Ignored files go with the worktree either way.
- Name the worktree itself. Pen refuses a symlink to one, and never removes the main checkout.
- Pen refuses a worktree whose entry in `.git/worktrees` doesn't name it exactly as Git writes it, or when another entry names a path Git could take for it, since Git would then remove another worktree, or the directory a symlink leads to. It also refuses when any entry's `gitdir` isn't valid UTF-8, or is relative and doesn't resolve (a directory in it is missing, or a symlink in it dangles), since it can't then tell which worktree Git takes that entry for. After an agent or a tool has changed an entry, run `git worktree repair` (or `git worktree prune` for one that's gone) once every session in the repo has ended.
- Pen refuses a worktree with another checkout of the repo or the repo's `.git` inside it, or a directory a sandbox writes (another project that a session ran in, or Pen's state and caches), since Git would delete it, repos and all with `--force`. It also refuses a worktree inside a directory another repo's sandbox writes, whose sessions it can't pause. It finds these from its own records of where sessions ran and from `.git/worktrees`, not from what's in the worktree.
- If Git removes the worktree's entry but can't delete everything in it, for example because an agent made a directory read-only, Pen removes what's left before it unpauses the sessions, never following a symlink, and says so. Pen never removes `/` or a path with fewer than three components once resolved (such as `/srv/wt`, or `/tmp/wt` on Linux, though on macOS that's `/private/tmp/wt`, which Pen does remove), a home directory or one holding it, or a directory where a file system is mounted. In those cases it says what Git left, and why, for you to remove yourself, and exits with 1.
- Then Pen removes the worktree's [Docker-in-Docker](#docker-in-docker) volume, if it has one, and says so, and its approvals. The branch stays, as with Git, and so do Pen's lock files.
- For a worktree whose directory is already gone (`prunable` in `pen worktree list`), Pen removes just its entry in `.git/worktrees`, as Git does, along with its Docker-in-Docker volume and approvals. Pen never runs `git worktree prune`, which acts on every entry, those of worktrees on drives that aren't mounted included. `pen worktree remove` refuses while any entry in `.git/worktrees` has a relative gitdir that doesn't resolve, which includes a gone worktree's own entry in a repo using `worktree.useRelativePaths` (Pen's own worktrees use absolute paths), so in that case run `git worktree prune` once every session in the repo has ended.
- Removing the worktree your shell is in works. Pen says so, and you'll need to `cd` out of it.
- Sessions in other checkouts end normally after the worktree is removed. A session in the main checkout that started after the worktree was made, and so saved the files of its entry in `.git/worktrees`, prints at its end a line for each of those protected files, saying it wasn't put back because its directory was removed during the session. That's expected: there are no warnings, and nothing is quarantined.

Worktrees share Git data, logins and caches. Each has its own `.pen/` settings and approvals, though Pen copies in what another checkout of the repo approved when a worktree asks for exactly that, and asks about the rest (see [approving project settings](#approving-project-settings)). Each also has its own [Docker-in-Docker](#docker-in-docker) daemon and data, and a local `pen allow` or `pen deny` updates sessions in that worktree only. Apart from `pen worktree add` and `pen worktree remove`, wait for **all** worktree sessions to end before running Git or `pen sign` on the host. Worktrees of bare repos are unsupported.

Run `pen worktree list` in the main checkout or any worktree to list the repo's checkouts. It reads `.git/worktrees` as files and never runs Git, so it's safe while sessions run, and it works even when your config has errors. It prints one line per checkout, the main checkout first and then the linked worktrees by path, with three tab-separated fields:

- the path
- the branch, or `(detached)` for a commit, or `(unknown)` when `HEAD` can't be read
- `running` when a session runs there under a live `pen` (an open session whose `pen` died, as `pen ps` shows, isn't counted), `idle` when none does, `prunable` when the worktree's directory is gone (`pen worktree remove <path>` removes its entry, or run `git worktree prune` once sessions end), or `unreadable` when its entry in `.git/worktrees` can't be read, in which case the entry's own path is shown

A session can rewrite the entries of worktrees created after it started, so treat what they show as the agent's word. Control characters are shown escaped (`\t`, `\n`, `\x1b`), so a path or branch can't add a field or a line. Past 1000 entries it stops with a note on stderr and still exits 0. Pen exits with 1 when it can't list `.git/worktrees`, after printing the main checkout. It refuses outside a repo and in a worktree of a bare repo. To run a program named `worktree` in the sandbox, use `pen run worktree`.

### Submodules

Initialize submodules on the host with `git submodule update --init --recursive` before starting Pen. Agents can work and commit inside an initialized submodule. If Pen refuses a submodule with its own `.git` directory, run `git submodule absorbgitdirs` on the host. Pen supplies only the selected GitHub owner's token, so private submodules under another owner need their own access.

## Network

Outbound HTTP and HTTPS traffic goes through a proxy that allows only listed domains. Other outbound protocols are blocked. The defaults cover common developer services including GitHub, npm and PyPI. Agents and tools add the domains they need when selected.

If a download or API call fails, run these commands on the host from the same project directory:

```sh
pen allow                       # show recently blocked domains
pen allow example.com           # allow one hostname
pen allow .example.com          # include subdomains
pen allow example.com --global  # allow it in every project
pen allow --defaults            # list Pen's built-in domains
```

Then retry the request in the agent. Pen saves the rule and updates running sessions in the same directory. With `--global`, it saves the rule in your user config and updates sessions across projects. If a live update fails, repeat the command even if the rule was already saved. To remove a rule, edit the config file that contains it and restart the affected sessions.

Allowed destinations can receive uploads. See [network and credential limits](limitations.md#network-and-credentials).

### Denying domains

```sh
pen deny gist.github.com
pen deny                        # list denied domains and where they came from
```

Deny takes precedence over defaults, tool domains and your own allow rules. An exact deny such as `gist.github.com` blocks that host even when `.github.com` is allowed. Use a leading dot to include subdomains, or `--global` to apply the rule across projects. Like `pen allow`, `pen deny` saves the rule and updates running sessions.

Rules match the hostname requested through the proxy, not what's sent over the connection. See [matching by name](limitations.md#matching-by-name).

### Open egress

If the project needs arbitrary domains, allow all of them with a quoted star. Add `--global` to open egress across projects.

```sh
pen allow '*'
```

Open egress still blocks:

- raw IP addresses and names that fail to resolve
- private destinations reached through the wildcard
- anything in `deny`

A domain allowed by name can still resolve to a private address. A project asking for `*` needs approval unless your user config already allows `*`. Pen warns at startup and shows `open` under EGRESS in `pen ps`. [Read the limits of open egress](limitations.md#open-egress).

## Configuration

| Location | What goes there |
|---|---|
| `~/.config/pen/config.toml` | Personal tools, network rules, hide patterns, GitHub tokens and environment variables |
| `~/.config/pen/home/` | Shared agent settings, instructions and shell config |
| `~/.local/state/pen/<key>/home/` | Each repo's [sandbox home](#sandbox-home), written by the agent: logins, transcripts, history and caches |
| `~/.cache/pen/` | Caches every repo's sandbox shares, such as the NuGet cache (`nuget/`). Safe to delete while no session runs |
| `.pen/config.toml` | Project tools, network rules, hide and replace rules, ports, Docker and GitHub owner |
| `.pen/Dockerfile` | Extra software the project needs |

Pen creates `~/.config/pen/` on first run, and `~/.cache/pen/` on the first session, excluding it from Time Machine on macOS. Both config files use TOML and reject unknown keys. Keep secrets in your user config, never in `.pen/`.

The `allow`, `deny`, `tools` and `hide` lists add together across files. Edits take effect at the next session. To change network rules in running sessions, use `pen allow` and `pen deny`.

Keep frequently used tools and shared agent settings in user config; put the setup a project needs in `.pen/`. For example:

```toml
# .pen/config.toml
tools = ["go"]
allow = ["docs.example.com"]
ports = [5173]
hide = [".env", "secrets/"]
```

Run `pen init` for a commented starting point. Review it before committing, then see [project approvals](#approving-project-settings).

### Logins and API keys

Log in inside the sandbox, once per repo. For Claude, start `pen claude` and follow its prompts. For Codex, run `pen codex login --device-auth`.

To pass an API key or token instead, put it under `[env]` in your user config. Every session receives these values.

```toml
# ~/.config/pen/config.toml
[env]
CLAUDE_CODE_OAUTH_TOKEN = "…"
```

Run `claude setup-token` to get a Claude token for this setup.

### GitHub

For private repos, create a fine-grained token for the owner in the `origin` remote:

- Scope it to the repositories you need.
- Give it read-only Contents access.
- Add read-only Issues or Pull requests access if the agent needs those.

Add the token to your user config, keyed by owner:

```toml
# ~/.config/pen/config.toml
[github]
my-org = "github_pat_…"
```

Pen supplies only the selected owner's token to Git and `gh`. To select an owner explicitly, set `github_owner = "my-org"` in project config. An owner different from `origin`'s needs approval.

Pen passes the token's permissions through unchanged, so a write-capable token lets the agent push. GitHub SSH remotes are rewritten to HTTPS inside the sandbox so Git can use the token; your host remotes stay as they were.

### Agent config (the home seed)

Put shared settings under `~/.config/pen/home/` using their usual home-relative paths. For example, `~/.config/pen/home/.codex/AGENTS.md` becomes `~/.codex/AGENTS.md` in the sandbox.

| Agent | Instructions | MCP server settings |
|---|---|---|
| Claude Code | `.claude/CLAUDE.md` | `mcpServers` in `.claude.json` |
| Codex | `.codex/AGENTS.md` | `[mcp_servers.<name>]` in `.codex/config.toml` |
| OpenCode | `.config/opencode/AGENTS.md` | `mcp` in `.config/opencode/opencode.json` |
| Pi | `.pi/agent/AGENTS.md` | `.pi/agent/mcp.json` |

Use the seed's `.gitconfig` to set the identity for sandbox commits.

- Seed files replace matching sandbox copies on each start.
- Removing a seed file leaves its last sandbox copy. To remove it entirely, delete that copy inside the sandbox too.
- For Claude's `.claude.json`, which also holds login state, the seed supplies only the `mcpServers` map and leaves other fields alone.
- Known agent credential files and `.docker/` are skipped, as is every entry named `.git` (a directory, file or link, in any case) at any depth, so a linked clone doesn't put a repo, its history or its remote URLs in every sandbox home. Pen warns at each session start, naming the first and counting the rest. Of `.claude/projects/`, only the current project's directories are copied: the project's own and, in a linked worktree, the main checkout's, which holds the auto memory Claude Code shares across a repo's worktrees. Each is named as Claude Code names it: from the path in Unicode NFC form, with each UTF-16 code unit other than an ASCII letter or digit as `-` (so an emoji gives two), and a name over 200 units cut to 200, then `-` and a hash of the path. On Linux, Pen uses the path as it is, so a project whose path there isn't in NFC doesn't get its directories.
- Each session copies the seed into its own directory on the host before it starts, and the sandbox sees only that copy, read-only. Pen never writes into the sandbox home from the host.
- A problem with the seed only gives a warning, and the session starts with what Pen could copy. Only failing to create the session's copy at all, on a full disk say, stops the start. So does failing to record the session's directories for the seed's link rules, such as another Pen holding that record's lock for ten seconds or the record being unreadable.

The seed can hold symlinks, including `~/.config/pen/home` itself, and Pen copies what they point to. For example, link `.claude/skills` to a skills directory you keep elsewhere. Sandbox edits to the copy don't reach the link's target.

- Pen doesn't follow a link into a directory a sandbox writes: a project or worktree a session has run in, a sandbox home, `~/.local/state/pen` or `~/.cache/pen`. Nor does it follow a link that passes through a symlink in one, or that leads into `~/.config/pen` outside the seed. It warns about each link it refuses, and these rules also apply to links inside a linked directory. A sandbox can plant links where it writes, so this keeps it from pointing your seed at your SSH keys.
- Pen remembers each project and worktree a session has run in, in that repo's state, by its path and its file system identity, so it usually still knows one that's been moved within its volume. A project or worktree moved to another volume, or on an external volume whose identity changes when it's mounted again, counts again once a session runs in it. `pen clean --stale` removes a moved or deleted project's state, so Pen forgets its directories until a session runs there again.
- The skip list, the `.git` rule and the `.claude/projects/` rule apply to linked files and directories too, by their paths in the seed.
- FIFOs, sockets and devices are skipped. Staging stops with a warning past 256 MB or 20,000 files and directories, keeping what it copied.
- Don't link broad directories such as your whole `~/.claude` or `~/.config`. They hold things like IDE lock tokens and `gh` credentials, which would then reach every sandbox.

### Sandbox home

Inside the sandbox, `~` is `/home/agent`. On the host it's `~/.local/state/pen/<key>/home/`, one per repo, where `<key>` is `pen-<directory name>-<hash>`. A repo's linked worktrees and concurrent sessions share it. It holds agent logins, transcripts, memory, shell history and caches such as Go modules and `~/.cargo`, and it stays until `pen clean` removes it. Run `pen home` in the repo to print its path. If no session has created it yet, Pen says so and still prints the path. `pen home` works even when your config has errors, and it never creates or changes the home. To run a program named `home` in the sandbox, use `pen run home`.

You can read and copy files from it on the host, but the agent wrote all of it: [treat it as untrusted](limitations.md#the-sandbox-home), and keep host Git, IDEs and Git-aware shell prompts out of it. At session end, and when you run `pen home`, Pen warns about Git repos it finds in the home and its agent config directories. To put your own settings in, use the [home seed](#agent-config-the-home-seed) rather than editing the home.

### Project settings

Commit `.pen/config.toml` to share tools, network rules and other project settings. Keep tokens and `[env]` in your user config; project config doesn't accept them.

#### Starting with `pen init`

`pen init` writes a commented `.pen/config.toml` and leaves an existing file in place. It looks up to three directories deep, skipping common build and dependency directories, and suggests:

- tools for .NET, Go, Rust and Java
- hide rules for files such as `.env`, private keys and `secrets/`, while leaving examples such as `.env.example` visible
- Docker and replacement settings, as comments

Review the file before committing it.

#### Approving project settings

A checkout can contain settings someone else wrote. Pen asks before a session uses any of these from `.pen/`:

- new allowed domains
- tools and tool versions, with the domains they add
- `docker = true`
- a `github_owner` different from `origin`'s owner
- a `.pen/Dockerfile` and its build context

Port forwarding, deny rules, hiding and replacement need no approval.

```sh
pen trust --list    # show pending requests
pen trust           # show the requests and ask for approval
pen trust --yes     # approve all pending requests without prompting
```

Approvals are per directory, including for linked worktrees. Before asking, Pen looks for the requests among the approvals of the repo's other checkouts, including worktrees since deleted, and copies over those that are identical: the same domain (or one under an approved wildcard), `*` (which domains approved by name don't cover), tool at the same version with the same domains, `github_owner`, `docker = true`, or Dockerfile build context with the same hash. It prints `approved in <path>: …` for them and asks about the rest. It takes approvals from one checkout only, never combining two, and only from a checkout whose approvals include everything this one already has (apart from an older Dockerfile build context, which the one copied over replaces), so a worktree never gets a combination you haven't approved together in one place. If this directory's approvals change while Pen asks (a second `pen` started there, say) so that the checkout it copies from no longer includes them all, Pen approves nothing and asks you to run it again, unless this directory already approves everything asked. When several checkouts match, Pen takes the one that covers the most requests, and on a tie the path that sorts first.

`pen trust --list` prints only what still needs approval. Requests that another checkout approved appear only in the `approved in <path>: …` line on stderr, so its output can be empty. Without a terminal, `pen trust` approves a request that another checkout fully covers, without `--yes`.

In a noninteractive session, Pen refuses settings that still need approval. `pen init` creates no approvals. `pen allow <domain>` without `--global` saves and approves the rule for that directory.

#### Extra software with a Dockerfile

Add `.pen/Dockerfile` for software that isn't available as a [tool](tools.md):

```dockerfile
FROM pen:latest
RUN apt-get update && apt-get install -y --no-install-recommends postgresql-client \
 && rm -rf /var/lib/apt/lists/*
```

`FROM pen:latest` includes your selected tools. Pen starts your requested program or shell instead of the Dockerfile's `CMD`.

**Build steps have direct network access, outside the session allowlist.** Pen shows the Dockerfile and a private snapshot of its build context for review, then builds from that approved snapshot. The context is `.pen/`, excluding `config.toml`. Changes to the context need another approval.

### Hiding files from the agent

Use `hide` in user or project config to show empty, read-only files or directories in the sandbox. Use `replace` in project config to show a read-only copy of a different file instead. Neither changes the files on the host.

```toml
# .pen/config.toml
hide = [".env", "secrets/", "**/*.pem"]
replace = { ".env" = ".pen/agent.env" }
```

This hides files named `.env`, directories named `secrets`, and PEM files at any depth. The project-root `.env` shows the contents of `.pen/agent.env` instead. Create that file yourself with safe values, and make sure the target already exists. A replacement wins over a hide rule for the same file, but a file inside a hidden directory can't be replaced.

Hide patterns match paths like this:

- A slash at the start or in the middle anchors the match to the project root.
- A trailing slash matches directories.
- `*` and `?` match within a path segment, and `**` as its own segment spans directories.
- Matching ignores case.

Pen reports what it hid or replaced when the session starts. These mounts have [filesystem limits and gaps](limitations.md#hidden-and-replaced-files), and Docker-in-Docker can bypass them.

<details>
<summary>Detailed pattern and replacement rules</summary>

- Character classes, backslashes, comments, negation, empty segments and `.` or `..` segments are invalid in hide patterns. Pen refuses patterns that hide the whole project or explicitly target `.git` or the top-level `.pen/`.
- A matched symlink can hide its target inside the project. Pen leaves links to outside the project or to missing paths alone. Hide patterns don't traverse symlinked directories. Read startup warnings for hard links, paths that couldn't be listed, and filesystem case or Unicode behavior.
- The replacement target and source are project-relative paths. Both must be regular files reached without symlinks. The target must be outside `.git/` and `.pen/`. The source must be outside `.git/`, visible under the hide rules, at most 1 MB, and have no other hard links. Pen copies it at session start.
- Use the inline `replace = { … }` form above, or put a `[replace]` table after all top-level keys. If you have a `.pen/Dockerfile`, a source in `.pen/` is part of the approved build context.
- A hide or replace mount can't overlap a mount Pen uses to protect Git. Pen allows up to 1,000 hide and replace mounts together. Hide a directory to cover its contents with one mount.

</details>

## Tools

Node LTS, npm, Python, pip, uv, Git and C build tools are in every session. Add other toolchains for one session with `--tool`, or every time with `tools` in config:

```sh
pen tools                     # list what's available
pen --tool go claude
pen --tool dotnet:10 codex
```

Pen offers .NET, Go, Rust, Java and CodeGraph as tools. See [tools and agents](tools.md) for versions, agent pinning, Node and Python packages, and setup notes for each toolchain.

## Dev servers

Forward a port, start the server inside the sandbox bound to `0.0.0.0`, and open it on the host:

```sh
pen --port 5173 claude
# inside the sandbox:
npx vite --host 0.0.0.0
# on the host: http://localhost:5173
```

Pen binds the same port on host loopback. Repeat `--port` for several ports, or set `ports = [5173]` in `.pen/config.toml` to forward it every time. Run `pen ps` to see active ports.

If a port is already in use, an explicit `--port` fails, while a configured port is skipped with a warning.

For ASP.NET Core on port 5000, forward `--port 5000` and set `ASPNETCORE_URLS=http://0.0.0.0:5000` inside the sandbox.

## Docker-in-Docker

For Testcontainers, Compose or image builds, give the session its own Docker daemon with `pen --docker claude`. To make it the project default, set `docker = true` in `.pen/config.toml`.

**The agent controls a privileged daemon in this mode.** It can bypass Git protections and file-hiding mounts. Enable it only for projects that need it. See [Docker-in-Docker limitations](limitations.md#docker-in-docker-and-the-git-protections).

- One Docker-in-Docker session can run per checkout at a time: the main checkout and each linked worktree can each run one. Each keeps its own daemon data, including pulled and built images, in its own Docker volume, so disk use grows with each worktree that uses `--docker`. A worktree's volume stays when you delete the worktree with plain Git or move it. `pen worktree remove` removes it, even for a worktree whose directory is already gone, and `pen clean` removes it along with the home.
- The daemon is at `DOCKER_HOST=tcp://dind-<hash>:2375`, where the hash is of the checkout's path. Its containers and builds use the session proxy, which Pen sets for that daemon in the sandbox home's `~/.docker/config.json`, so sessions in a repo's worktrees each keep their own. Published ports are at `dind:<port>` inside the sandbox. Inside a `--docker` session, use `$DOCKER_HOST` to reach the daemon: a script that passes `-H tcp://dind:2375` doesn't get the session's proxy for its containers, because the Docker client uses the per-daemon proxy entry only when the host string is exactly `$DOCKER_HOST`. Any other spelling falls back to the `default` entry in `config.json`, if there is one.
- Add service names to `NO_PROXY` when containers need to talk to each other.
- On rootful Linux, pass `--user` when child containers need to write to the checkout as you.

## Upgrading and cleaning up

### Update Pen itself

With Homebrew, run `brew upgrade pen`. With a release binary, download the new archive from [Releases](https://github.com/mmonteleone/pen/releases) and replace `pen` as you [installed it](../README.md#install). From a source checkout, run `git pull` and `cli/install.sh`. If the bundled base image files changed, the next session rebuilds the image.

### Update agents and tools

Run `pen upgrade` to rebuild the base image and pull newer proxy and Docker-in-Docker images. It rebuilds the tools and agents from your config and from the current project's approved tools and Dockerfile. Other combinations rebuild on their next use. Agents set to `latest` refresh, and exact pins stay pinned. Use `pen upgrade --no-cache` to bypass the build cache. Logins, config and the Pen CLI version stay as they were.

### Clean up

Both commands show what they'll remove and ask before deleting project data or old images.

| Command | Removes |
|---|---|
| `pen clean` | This repo's [sandbox home](#sandbox-home), including agent logins and shell history, plus the Docker-in-Docker data of its main checkout and every worktree |
| `pen clean --stale` | State and images left by moved or deleted projects, plus tool images built on an older base |
| Delete `~/.cache/pen/nuget` by hand | The NuGet cache every repo's sandbox shares, to reset it. Do it while no session runs |

`pen clean` keeps project files, personal config, project approvals and blocked-domain logs. It applies across worktrees and refuses to run while a session or `pen sign` is active in the repo.

Before running `pen clean --stale`, mount any external drives that hold projects, since a missing mount looks like a deleted project. Pen lists state it can't identify so you can review it manually.

#### Projects with an unfinished session

`pen clean --stale` skips a moved or deleted project whose session hasn't ended, because its saved copies of protected Git files may be the only good ones. **Keep its session files until you've recovered those copies.**

1. Exit the agent if it's still running.
2. If possible, restore the project to its recorded path and run `pen clean` there to finish recovery. Decline the cleanup prompt if you want to keep the sandbox.
3. If you can't put the project back, use the paths Pen prints to save the protected copies and compare them with the project's Git files. Then follow the printed cleanup steps. This manual path skips Pen's Git check.

If Pen reports an unreadable session, check its permissions and retry.

## Commands

Run `pen --help` for the full CLI help or `pen <subcommand> --help` for one command.

| Command | What it does |
|---|---|
| `pen [options] [command…]` | Open a shell or run a program in the sandbox |
| `pen run [options] [--] <command…>` | Run a program explicitly, including one named like a Pen subcommand |
| `pen ps`, `pen ls` | List sessions, ports, tools and egress mode across projects |
| `pen home` | Print the path of this repo's [sandbox home](#sandbox-home) on the host and warn about Git repos in it |
| `pen worktree list` | List this repo's main checkout and [worktrees](#worktrees), with each one's branch and whether a session runs there |
| `pen worktree add <path> [-b <branch> \| --detach] [<commit-ish>]` | Create a linked [worktree](#worktrees), pausing the repo's sessions for the Git calls |
| `pen worktree remove <path> [--force]` | Remove a linked [worktree](#worktrees) and its Docker-in-Docker volume and approvals, pausing the repo's sessions for the Git call |
| `pen tools` | List available tools, agents and their default versions |
| `pen init` | Create a project config from a template and detected settings |
| `pen allow` | List domains blocked in the last seven days that are still restricted |
| `pen allow --defaults` | List the built-in allowed domains |
| `pen allow <domain…> [--global]` | Save and apply allow rules |
| `pen deny` | List denied domains and affected allow rules |
| `pen deny <domain…> [--global]` | Save and apply deny rules |
| `pen trust`, `pen trust --list`, `pen trust --yes` | Review or approve requested project settings |
| `pen sign [<base>]` | Sign unpushed commits with your host key |
| `pen upgrade [--no-cache]` | Rebuild the base, agent and tool images |
| `pen clean [--stale]` | Reset this sandbox or clear stale state across projects |

| Option | Short | Applies to |
|---|---|---|
| `--docker` | `-d` | Sessions |
| `--port <port>` | `-p` | Sessions, repeatable |
| `--tool <name[:version]>` | `-t` | Sessions, repeatable |
| `--global` | `-g` | `allow`, `deny` |
| `--yes` | `-y` | `trust` |

Write short options separately, as in `pen -d -p 5173 claude`.

## Differences from running on the host

- Pasting images into the sandboxed agent is unsupported. Save images in the project and give the agent their paths.
- Forward ports to reach sandbox servers from your browser. See [dev servers](#dev-servers).
- The proxy carries HTTP and HTTPS only. GitHub SSH remotes are rewritten to HTTPS.
- Use current time zone names such as `America/Los_Angeles`. To use a legacy name such as `US/Pacific`, select the [.NET tool](tools.md#net), which includes `tzdata-legacy`, or install that package in a [project Dockerfile](#extra-software-with-a-dockerfile).
