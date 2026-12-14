# Configuration

Pen needs no configuration to start. Add it when you want tokens, shared agent settings, toolchains, or network rules to persist, or to share a project's setup through Git.

- [Where settings live](#where-settings-live)
- [Logins and API keys](#logins-and-api-keys)
- [GitHub](#github)
- [Agent config (the home seed)](#agent-config-the-home-seed)
- [Sandbox home](#sandbox-home)
- [Project settings](#project-settings): [`pen init`](#starting-with-pen-init), [approvals](#approving-project-settings), [Dockerfile](#extra-software-with-a-dockerfile)
- [Hiding files from the agent](#hiding-files-from-the-agent)

For network rules, see [network](network.md). For toolchains, see [tools and agents](tools.md).

## Where settings live

| Location | What goes there |
|---|---|
| `~/.config/pen/config.toml` | Personal tools, network rules, hide patterns, GitHub tokens, and environment variables |
| `~/.config/pen/home/` | Shared agent settings, instructions, and shell config |
| `~/.local/state/pen/<key>/home/` | Each repo's [sandbox home](#sandbox-home), written by the agent: logins, transcripts, history, and caches |
| `~/.cache/pen/` | Caches every repo's sandbox shares, such as the NuGet cache (`nuget/`). Safe to delete while no session runs |
| `.pen/config.toml` | Project tools, network rules, hide and replace rules, ports, Docker, and GitHub owner |
| `.pen/Dockerfile` | Extra software the project needs |

Pen creates `~/.config/pen/` on first run and `~/.cache/pen/` on the first session. On macOS it excludes the cache from Time Machine. Both config files use TOML and reject unknown keys. Keep secrets in your user config, never in `.pen/`.

The `allow`, `deny`, `tools`, and `hide` lists add together across files. Edits take effect at the next session. To change network rules in running sessions, use `pen allow` and `pen deny`.

Keep frequently used tools and shared agent settings in user config. Use `.pen/` for the setup a project needs. For example:

```toml
# .pen/config.toml
tools = ["go"]
allow = ["docs.example.com"]
ports = [5173]
hide = [".env", "secrets/"]
```

Run [`pen init`](#starting-with-pen-init) for a commented starting point.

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

Inside the sandbox, `~` is `/home/agent`. On the host it's `~/.local/state/pen/<key>/home/`, one per repo, where `<key>` is `pen-<directory name>-<hash>`. A repo's linked worktrees and concurrent sessions share it. It holds agent logins, transcripts, memory, shell history, and caches such as Go modules and `~/.cargo`, and it stays until `pen clean` removes it.

Run `pen home` in the repo to find the directory on the host, even if your config has errors. The command doesn't create or change the home. If it doesn't exist yet, Pen prints the path with a note that the first session will create it. Scripts can capture the path from stdout, with notes and warnings sent separately to stderr.

To run a program named `home` in the sandbox, use `pen run home`.

You can read and copy files from the home on the host, but [treat them as untrusted](limitations.md#the-sandbox-home) because the agent wrote them. Keep host Git, IDEs, and Git-aware shell prompts out of the directory. At session end, and when you run `pen home`, Pen warns about Git repos found by its limited scan of the home and agent config directories. To put your own settings in, use the [home seed](#agent-config-the-home-seed) rather than editing the home.

## Project settings

Commit `.pen/config.toml` to share tools, network rules, and other project settings. Tokens and `[env]` belong in your user config and aren't accepted in project config.

### Starting with `pen init`

`pen init` writes a commented `.pen/config.toml` and leaves an existing file in place. It looks up to three directories deep, skipping dependency and build directories such as `node_modules`, and fills in:

- tools for .NET, Go, Rust, and Java, from files such as `global.json`, `go.mod`, `Cargo.toml`, `pom.xml`, and `build.gradle`
- hide rules for files such as `.env`, private keys, and `secrets/`, while leaving examples such as `.env.example` visible

Each filled-in line has a comment saying what it was found from. Every other setting, including Docker and replacements, is there as a comment. Review the file before committing it. The tools it adds need [approval](#approving-project-settings) like any other change to `.pen/`.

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

`pen trust --list` reports only what still needs approval and changes nothing. It describes reusable approvals on stderr, so stdout can be empty. Without a terminal, a session or `pen trust` proceeds only when existing or reusable approvals cover every request. In scripts, review the requests with `--list` before approving them with `--yes`.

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

- Character classes, backslashes, comments, negation, empty segments, and `.` or `..` segments are invalid in hide patterns. Pen refuses patterns that hide the whole project or explicitly target `.git` or the top-level `.pen/`.
- A matched symlink can hide its target inside the project. Pen leaves links to outside the project or to missing paths alone. Hide patterns don't traverse symlinked directories. Read startup warnings for hard links, paths that couldn't be listed, and filesystem case or Unicode behavior.
- The replacement target and source are project-relative paths. Both must be regular files reached without symlinks. The target must be outside `.git/` and `.pen/`. The source must be outside `.git/`, visible under the hide rules, at most 1 MB, and have no other hard links. Pen copies it at session start.
- Use the inline `replace = { … }` form above, or put a `[replace]` table after all top-level keys. If you have a `.pen/Dockerfile`, a source in `.pen/` is part of the approved build context.
- A hide or replace mount can't overlap a mount Pen uses to protect Git, including a submodule's checkout. Pen allows up to 1,000 hide and replace mounts together. Hide a directory to cover its contents with one mount.

</details>
