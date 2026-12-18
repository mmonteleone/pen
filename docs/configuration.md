# Configuration

Run `pen init` to create a `.pen/config.toml` you can share with your team. Keep personal defaults in `~/.config/pen/config.toml`. Both files are optional.

- [Log in or supply API keys](#logins-and-api-keys) · [Access private GitHub repos](#github)
- [Share agent settings](#agent-config-the-home-seed) · [Find a repo's sandbox home](#sandbox-home)
- [Configure a project](#project-settings) · [Review approvals](#approving-project-settings) · [Add a Dockerfile](#extra-software-with-a-dockerfile)
- [Hide or replace files](#hiding-files-from-the-agent) · [Protect files](#protecting-files-host-tools-act-on) · [Set network rules](network.md) · [Choose tools](tools.md)

## Where settings live

| Location | What goes there |
|---|---|
| `~/.config/pen/config.toml` | Personal tools, network rules, hide and protect lists, GitHub tokens, and environment variables |
| `~/.config/pen/home/` | Shared agent settings, instructions, and shell config |
| `~/.local/state/pen/<key>/home/` | Each repo's [sandbox home](#sandbox-home), written by the agent: logins, transcripts, history, and caches |
| `~/.cache/pen/` | Caches every repo's sandbox shares, such as the NuGet cache (`nuget/`). Safe to delete while no session runs |
| `.pen/config.toml` | Project tools, network rules, hide, replace and protect rules, ports, Docker, and GitHub owner |
| `.pen/Dockerfile` | Extra software the project needs |

Pen creates `~/.config/pen/` on first run and `~/.cache/pen/` on the first session. On macOS it excludes the cache from Time Machine. Both config files use TOML and reject unknown keys. Keep secrets in your user config, never in `.pen/`.

Pen combines the `allow`, `deny`, `tools`, `hide`, and `protect` lists from both files. Deny rules take precedence, even for domains added by a toolchain. File edits apply to new sessions. To update running sessions, use [`pen allow` and `pen deny`](network.md).

For example, this project adds Go, allows a documentation site, forwards a dev server port, and hides local secrets.

```toml
# .pen/config.toml
tools = ["go"]
allow = ["docs.example.com"]
ports = [5173]
hide = [".env", "secrets/"]
```

## Logins and API keys

Log in inside the sandbox, once per repo. For Claude, start `pen claude` and follow its prompts. For Codex, run `pen codex login --device-auth`. The login lives in the repo's [sandbox home](#sandbox-home), so its worktrees share it.

To skip the per-repo login, put an API key or token under `[env]` in your user config. Every session in every project receives these values. For Claude, `claude setup-token` creates a long-lived token for this:

```toml
# ~/.config/pen/config.toml
[env]
CLAUDE_CODE_OAUTH_TOKEN = "…"
```

`[env]` can't set variables Pen manages, such as `HOME`, `GH_TOKEN`, `DOCKER_HOST`, and the proxy variables. It also refuses `LD_*` and a few others that glibc would act on while the sandbox starts as root: `GCONV_PATH`, `GETCONF_DIR`, `HOSTALIASES`, `LOCPATH`, `MALLOC_TRACE`, `NLSPATH`, `RESOLV_HOST_CONF`, and `TZDIR`.

## GitHub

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

Pen passes the token's permissions through unchanged, so a write-capable token lets the agent push. Inside the sandbox, Pen rewrites GitHub SSH remotes to HTTPS so Git can use the token. Your host remotes stay as they were.

## Agent config (the home seed)

Put settings you want in every sandbox under `~/.config/pen/home/`, using their usual home-relative paths. For example, `~/.config/pen/home/.codex/AGENTS.md` becomes `~/.codex/AGENTS.md` in the sandbox.

| Agent | Instructions | MCP server settings |
|---|---|---|
| Claude Code | `.claude/CLAUDE.md` | `mcpServers` in `.claude.json` |
| Codex | `.codex/AGENTS.md` | `[mcp_servers.<name>]` in `.codex/config.toml` |
| OpenCode | `.config/opencode/AGENTS.md` | `mcp` in `.config/opencode/opencode.json` |
| Pi | `.pi/agent/AGENTS.md` | `.pi/agent/mcp.json` |

Pen creates a starter seed on first run, including a `.gitconfig` with your Git name and email when it can read them. Edit that file to choose the identity for sandbox commits. Your host signing keys and credential helpers aren't copied.

Seed files replace matching sandbox files on each start. If you remove a seed file, its last sandbox copy stays. Known credential files, Docker settings, and `.git` entries are skipped. For Claude's `.claude.json`, only the `mcpServers` map is applied, preserving login state.

You can link individual skills or settings directories into the seed. Pen copies their contents, so sandbox edits don't change the originals. See [Home seed](home-seed.md) for examples, link restrictions, and Claude project memory.

## Sandbox home

Run `pen home` in the repo to find its sandbox home on the host. Inside the sandbox, it's `/home/agent`. Linked worktrees and concurrent sessions share logins, transcripts, memory, shell history, and caches such as Go modules and `~/.cargo`. They survive image rebuilds until you run [`pen clean`](reference.md#clean-up).

`pen home` prints the full path to `~/.local/state/pen/<key>/home/`, where `<key>` is `pen-<directory name>-<hash>`. It works even if your config has errors or the first session hasn't created the directory yet. The command leaves the directory untouched and sends notes and warnings to stderr so scripts can read the path from stdout.

You can read and copy files from the home on the host, but [treat them as untrusted](limitations.md#the-sandbox-home) because the agent wrote them. Keep host Git, IDEs, and Git-aware shell prompts out of the directory. At session end, and when you run `pen home`, Pen warns about Git repos found by its limited scan of the home and agent config directories. Use the [home seed](#agent-config-the-home-seed) to change settings across repos.

To run a program named `home` in the sandbox, use `pen run home`.

## Project settings

Commit `.pen/config.toml` to share tools, network rules, and other project settings. Tokens and `[env]` belong in your user config and aren't accepted in project config.

### Starting with `pen init`

`pen init` writes a commented `.pen/config.toml` and leaves an existing file in place. It looks up to three directories deep, skipping dependency and build directories such as `node_modules`, and fills in:

- tools for .NET, Go, Rust, and Java, from files such as `global.json`, `go.mod`, `Cargo.toml`, `pom.xml`, and `build.gradle`
- hide rules for files such as `.env`, private keys, and `secrets/`, while leaving examples such as `.env.example` visible
- protect rules for the files and directories it finds that host tools act on, such as `.vscode/`, `.mcp.json`, and `.envrc`. It lists the others it knows, commented out

Comments identify the files behind each suggestion and show how to enable other settings, including Docker and replacements. Check the suggestions before committing. You'll still need to approve any new tools.

### Approving project settings

A checkout can contain settings someone else wrote. Pen asks before a session uses any of these from `.pen/`:

- new allowed domains
- tools and tool versions, with the domains they add
- `docker = true`
- a `github_owner` different from `origin`'s owner
- a `.pen/Dockerfile` and its build context

Port forwarding, deny rules, hiding, and replacement need no approval.

```sh
pen trust --list    # show pending requests
pen trust           # show the requests and ask for approval
pen trust --yes     # approve all pending requests without prompting
```

Approvals are stored per checkout. Before asking, Pen reuses matching approvals from one other checkout of the same repo and prints `approved in <path>: …`. A new worktree with the same setup can start without another prompt. Pen asks about any remaining requests and never combines approvals from multiple checkouts.

`pen trust --list` reports only what still needs approval and changes nothing. It describes reusable approvals on stderr, so stdout can be empty. Without a terminal, sessions and plain `pen trust` require existing or reusable approvals for every request. In scripts, review the requests with `pen trust --list` before approving them with `pen trust --yes`.

`pen init` creates no approvals. `pen allow <domain>` without `--global` saves and approves the rule for that checkout.

<details>
<summary>How approvals carry between checkouts</summary>

Pen matches each request against one other checkout's stored approvals:

- a domain as written or under an approved wildcard (`*` covers only another `*` request, since a named domain can reach private addresses too)
- a tool at the same version, with all the domains the request asks for
- the same `github_owner` or `docker = true`
- a Dockerfile build context with the same hash, checked on a private copy

The source checkout must also approve everything this checkout already approves, except an older Dockerfile context being replaced. This prevents creating a combination you haven't approved together. Pen uses the eligible checkout that covers the most requests, breaking ties by path order. Plain Git leaves a removed worktree's approvals available for reuse, but `pen worktree remove` deletes them.

If another Pen command changes this checkout's approvals during a prompt and the source no longer covers them, Pen records nothing and asks you to retry, unless this checkout already approves everything requested.

</details>

### Extra software with a Dockerfile

Add `.pen/Dockerfile` for software that isn't available as a [tool](tools.md):

```dockerfile
FROM pen:latest
RUN apt-get update && apt-get install -y --no-install-recommends postgresql-client \
 && rm -rf /var/lib/apt/lists/*
```

`FROM pen:latest` includes your selected tools. Pen starts your requested program or shell instead of the Dockerfile's `CMD`. If the Dockerfile sets `USER` for build steps, switch back to `USER root` at its end: Pen's entrypoint starts as root and switches to your user itself.

**Build steps have direct network access, outside the session allowlist.** Pen shows the Dockerfile and a private snapshot of its build context for review, then builds from that approved snapshot. The context is `.pen/`, excluding `config.toml`. Changes to the context need another approval.

## Hiding files from the agent

**Check the [limits of file hiding](limitations.md#hidden-and-replaced-files) before relying on it.** Pen matches files at startup. Git history stays readable, alternate spellings can expose a file on case-insensitive filesystems, and `--docker` containers can bypass these mounts.

Use `hide` in user or project config to show empty, read-only files or directories in the sandbox. Use `replace` in project config to show a read-only copy of a different file instead. Neither changes the files on the host.

```toml
# .pen/config.toml
hide = [".env", "secrets/", "**/*.pem"]
replace = { ".env" = ".pen/agent.env" }
```

Create `.pen/agent.env` with test values and make sure the root `.env` already exists. The agent sees the test values there because `replace` takes precedence over `hide` for the same file.

The other `.env` files, directories named `secrets`, and PEM files appear empty at any depth. You can't replace a file inside a hidden directory.

Hide patterns match paths like this:

- A slash at the start or in the middle anchors the match to the project root.
- A trailing slash matches directories.
- `*` and `?` match within a path segment, and `**` as its own segment spans directories.
- Matching ignores case.

Pen reports what it hid or replaced when the session starts.

<details>
<summary>Detailed pattern and replacement rules</summary>

- Character classes, backslashes, comments, negation, empty segments, and `.` or `..` segments are invalid in hide patterns. Pen refuses patterns that hide the whole project or explicitly target `.git` or the top-level `.pen/`.
- A matched symlink can hide its target inside the project. Pen leaves links to outside the project or to missing paths alone. Hide patterns don't traverse symlinked directories. Read startup warnings for hard links, paths that couldn't be listed, and filesystem case or Unicode behavior.
- The replacement target and source are project-relative paths. Both must be regular files reached without symlinks. The target must be outside `.git/` and `.pen/`. The source must be outside `.git/`, visible under the hide rules, at most 1 MB, and have no other hard links. Pen copies it at session start.
- Use the inline `replace = { … }` form above, or put a `[replace]` table after all top-level keys. If you have a `.pen/Dockerfile`, a source in `.pen/` is part of the approved build context.
- A hide or replace mount can't overlap a mount Pen uses to protect Git, including a submodule's checkout. Pen allows up to 1,000 hide and replace mounts together. Hide a directory to cover its contents with one mount.

</details>

## Protecting files host tools act on

**Read the [limits of protecting files](limitations.md#protected-files) before relying on it.** Pen mounts protected paths at startup. A path the host replaces is briefly unprotected, and some names get past a mount on macOS.

Some project files run code on your machine without asking: editor tasks, MCP server lists, `.envrc`. The agent normally edits the project, so it could change them. Use `protect` in user or project config to make those paths read-only in the sandbox. The agent can still read them. Writes fail with a read-only error, and the files on the host stay yours to edit.

```toml
# .pen/config.toml
protect = [".vscode/", ".mcp.json", ".envrc", ".claude/settings.json"]
```

- **A trailing `/` marks a directory.** Everything in it is read-only: the agent can't create, rename, or remove anything there, or change what's there through the directory. A file with another hard link elsewhere in the project can still be changed through that link ([limitations](limitations.md#protected-files)). A directory is protected whether or not it exists. If it doesn't, Pen creates an empty one and leaves it in place (Git ignores empty directories).
- **Without it, an existing path is protected as what it is,** and a missing one is taken as a file. Pen refuses to start if an entry ending in `/` names a file.
- **Files are protected only if they exist.** Pen warns at startup about a protected file that doesn't, and the agent can create it. Create the file, even empty, to protect it.
- **Prefer directories.** On macOS, another spelling of a file's name (`.ENVRC` for `.envrc`) can get past its mount, while a directory's mount holds. Protect `.vscode/` rather than `.vscode/tasks.json` where you can. A file such as `.claude/settings.json` has to be protected as a file, since Claude Code writes other files in `.claude/`.
- **Paths are literal.** They're relative to the project and take no wildcards. They can't be or reach into `.git` or `.pen/`, which Pen protects itself.
- **Adding a path needs no approval,** even in project config, since it only limits the agent. Because `.pen/` is read-only in the sandbox, the agent can't remove an entry. A change to it arrives in a commit you review.
- **It doesn't override `hide` or `replace`.** A path both hidden and protected is hidden, and a replaced file is replaced.

`pen init` turns on the common paths it finds in the project and lists the rest, commented out. It leaves out `.claude/settings.local.json`: Claude Code writes that file itself when you choose "don't ask again", and protecting it makes that fail.

At startup, Pen lists what it protected, with the rest of what it hid or replaced.

### What the session end reports

A mount can't stop everything. When the session ends, Pen reports each protected path that:

- is a file the session created, because it was missing at startup
- was replaced, removed, or renamed, on the host or through another spelling of its name
- is the same file but holds something else, which another name for it makes possible (another spelling on macOS, or a hard link)
- lost its mount while the session ran, because you or a tool replaced or removed it on the host. Pen protects it again within about a second, but anything the agent had open there stays writable until the session ends
- couldn't be checked, or whose record Pen couldn't trust, in which case it says it can't tell which paths lost their protection

Review each one before your tools use it. Paths are relative to the project, and a report lists the first 20 and counts the rest.

<details>
<summary>Details</summary>

- A protected path, with the project's own path in front of it, can be at most 4,096 characters. Pen refuses to start and names the entry if it's longer.
- Directories above a nested protected path (`.claude/` for `.claude/settings.json`) are bound over themselves, so the agent can't rename one away and recreate the path. They can't be renamed or removed during the session, and renames and hard links across them fail. `mv` copies instead.
- A protected path can't overlap a mount Pen uses to protect Git, including a submodule's checkout. Pen refuses to start and names the entry.
- Pen allows up to 1,000 hide, replace, and protect mounts together, and the directories bound over themselves count too.
- Protected paths are enforced in the agent's container. With `--docker`, containers the agent starts in Docker-in-Docker don't get these mounts and can change protected paths. Pen warns at startup.

</details>
