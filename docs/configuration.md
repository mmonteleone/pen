# Configuration

Run `pen init` to create a `.pen/config.toml` you can share with your team. Keep personal defaults in `~/.config/pen/config.toml`. Both files are optional.

- [Log in or supply API keys](#logins-and-api-keys) · [Access private GitHub repos](#github)
- [Share agent settings](#agent-settings-and-the-sandbox-home) · [Find a repo's sandbox home](sandbox-home.md)
- [Configure a project](#project-settings) · [Review approvals](#approving-project-settings) · [Add a Dockerfile](#extra-software-with-a-dockerfile)
- [Hide or replace files](#hiding-files-from-the-agent) · [Protect files](#protecting-files-host-tools-act-on) · [Set network rules](network.md) · [Choose tools](tools.md)

## Where everything lives

You edit these:

| Location | Applies to | What goes there |
|---|---|---|
| `~/.config/pen/config.toml` | Every project | Personal tools, network rules, hide and protect lists, GitHub tokens, environment variables, and the list of [files to share from your home](#agent-settings-and-the-sandbox-home) |
| `~/.config/pen/seed/` | Every project | The home seed: [files only sandboxes should see](sandbox-home.md#the-home-seed) |
| `.pen/config.toml` | One project | Tools, network rules, hide, replace, and protect rules, ports, Docker, and GitHub owner |
| `.pen/Dockerfile` | One project | Extra software the project needs |

Pen manages these:

| Location | Applies to | What's there |
|---|---|---|
| `~/.local/state/pen/<key>/home/` | One repo | The [sandbox home](sandbox-home.md): logins, transcripts, agent memory, shell history, and tool caches |
| The rest of `~/.local/state/pen/<key>/` | One repo | Project approvals, network logs, and records of open sessions |
| `~/.config/pen/defaults/` | Every project | The [Git name and email](sandbox-home.md#pens-defaults) for sandbox commits |
| `~/.cache/pen/` | Every project | Shared caches, such as NuGet's (`nuget/`). Safe to delete while no session runs |
| Docker volumes named `<key>_dind…` | One checkout | Images and data from [`--docker` sessions](sessions.md#docker-in-docker) |

`<key>` is `pen-<directory name>-<hash>`. Run `pen home` in a repo to see its path.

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

Log in inside the sandbox, once per repo. For Claude, start `pen claude` and follow its prompts. For Codex, run `pen codex login --device-auth`. The login lives in the repo's [sandbox home](sandbox-home.md), so its worktrees share it.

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

## Agent settings and the sandbox home

Each repo has its own [sandbox home](sandbox-home.md), which keeps logins, history, and caches between sessions. It starts with Pen's defaults and none of your own files. To use your own instructions, skills, and dotfiles in every sandbox, list them in your user config:

```toml
# ~/.config/pen/config.toml
[home]
inherit = [".codex/AGENTS.md", ".claude/skills/", ".bashrc"]
```

Pen copies these files from your home directory, so nothing a sandbox does changes the originals. For files that only sandboxes should see, use `~/.config/pen/seed/`, laid out like a home directory. If the same file is in both, sandboxes get the one from `~/.config/pen/seed/`.

- **Share only what every repo may read.** Whole directories such as `.claude/` can hold credentials and other projects' conversations.
- **Your settings files replace Pen's.** Keep the [settings that turn off permission prompts](sandbox-home.md#pens-defaults) if you share one.
- **A sandbox can change its copy.** That repo then keeps its own version until you run `pen home reset <path>`. `pen home --explain` shows which files those are.

See [Sandbox home](sandbox-home.md) for where each agent looks for instructions and MCP servers, what Pen leaves out, and how updates reach a repo.

## Project settings

Commit `.pen/config.toml` to share tools, network rules, and other project settings. Tokens and `[env]` belong in your user config and aren't accepted in project config.

### Starting with `pen init`

`pen init` writes a commented `.pen/config.toml` and leaves an existing file in place. It looks up to three directories deep, skipping dependency and build directories such as `node_modules`, and fills in:

- tools for .NET, Go, Rust, and Java, from files such as `global.json`, `go.mod`, `Cargo.toml`, `pom.xml`, and `build.gradle`
- hide rules for files such as `.env`, private keys, and `secrets/`, while leaving examples such as `.env.example` visible
- protect rules for files host tools run, such as `.vscode/`, `.mcp.json`, and `.envrc`

Comments identify the files behind each suggestion and show how to enable other settings, including Docker and replacements. Check the suggestions before committing. You'll still need to approve any new tools.

### Approving project settings

A checkout can contain settings someone else wrote. Pen asks before a session uses any of these from `.pen/`:

- new allowed domains
- tools and tool versions, with the domains they add
- `docker = true`
- a `github_owner` different from `origin`'s owner
- a `.pen/Dockerfile` and its build context

Port forwarding, deny rules, hiding, replacement, and protected paths need no approval.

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
- A hide or replace mount can't overlap a mount Pen uses to protect Git, including a submodule's checkout. Pen allows up to 1,000 hide, replace, and [protect](#protecting-files-host-tools-act-on) mounts together. Hide a directory to cover its contents with one mount.

</details>

## Protecting files host tools act on

Some project files run code on your machine without asking, such as editor tasks, MCP server lists, and `.envrc`. List them under `protect` in user or project config to make them read-only in the sandbox. The agent can still read them, and you can still edit them on the host.

```toml
# .pen/config.toml
protect = [".vscode/", ".mcp.json", ".envrc", ".claude/settings.json"]
```

**Check the [limits of protecting files](limitations.md#protected-files) before relying on it.** Protection lapses briefly when the host replaces a file, another spelling of a filename can get past it on macOS, and `--docker` containers can bypass it.

- End a directory with `/`. If it doesn't exist, Pen creates it empty, so the agent can't add one.
- A file has to exist to be protected. Pen warns about a missing one, since the agent can create it. Create it yourself, even empty.
- Prefer a directory to a file inside it. On macOS, another spelling gets past a file's mount but not a directory's.
- Write paths relative to the project, without wildcards. Pen already protects `.git` and `.pen/`.

`pen init` turns on the common paths it finds and lists the others commented out. It leaves out `.claude/settings.local.json`, because Claude Code writes that file when you choose "don't ask again".

Pen lists what it protected when a session starts. At the end, it warns about each protected path that was created, changed, replaced, or removed, and any that lost protection along the way. Review those before your tools use them. Your own edits during the session can show up too.

<details>
<summary>Detailed protection rules</summary>

- If `hide` or `replace` covers the same path, it takes precedence.
- Pen refuses to start if an entry ending in `/` names a file, or if a symlink is anywhere on an entry's path.
- The agent can't rename or remove a directory above a protected path, such as `.claude/` for `.claude/settings.json`, during the session.
- A protected path can't overlap a mount Pen uses to protect Git, including a submodule's checkout.
- Pen allows up to 1,000 hide, replace, and protect mounts together, counting the directories above protected paths.

</details>
