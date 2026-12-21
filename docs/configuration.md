# Configuration

Run `pen init` to create a `.pen/config.toml` you can share with your team. Keep personal defaults in `~/.config/pen/config.toml`. Both files are optional.

- [Log in or supply API keys](#logins-and-api-keys) · [Access private GitHub repos](#github)
- [Share agent settings](#agent-config-the-home-seed) · [Find a repo's sandbox home](#sandbox-home)
- [Configure a project](#project-settings) · [Review approvals](#approving-project-settings) · [Add a Dockerfile](#extra-software-with-a-dockerfile)
- [Hide or replace files](#hiding-files-from-the-agent) · [Protect files](#protecting-files-host-tools-act-on) · [Set network rules](network.md) · [Choose tools](tools.md)

## Where settings live

| Location | What goes there |
|---|---|
| `~/.config/pen/config.toml` | Personal tools, network rules, hide and protect lists, GitHub tokens, environment variables, and `[home].inherit`, the list of files in your home to [share with sandboxes](#agent-config-the-home-seed) |
| Files you select under `~/` | Instructions, skills, and dotfiles you already keep on the host, which `[home].inherit` copies into each sandbox home |
| `~/.config/pen/home/` | The seed: files for the sandbox only, laid out like a home, shared by every repo |
| `~/.local/state/pen/<key>/home/` | Each repo's complete [sandbox home](#sandbox-home), written by the agent and by Pen's refresh: logins, transcripts, history, caches, and local edits and deletions that win over the sources |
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

Each repo's [sandbox home](#sandbox-home) is one ordinary directory, mounted at `/home/agent`. Pen fills it from up to three sources and then leaves it to the agent. From lowest to highest precedence for a given path:

| Layer | Source | Scope |
|---|---|---|
| 1. Defaults | Pen's own files (below) and a `~/.config/pen/defaults/.gitconfig` with your host's Git name and email, rendered once | Every repo |
| 2. Inherited | Files in your home that `[home].inherit` in `~/.config/pen/config.toml` selects | Every repo |
| 3. Seed | `~/.config/pen/home/`, laid out like a home | Every repo |
| 4. Sandbox home | What the agent and you write there: logins, state, local edits and remembered deletions | One repo and its worktrees |

A higher layer's file wins whole, with its comments and formatting. Directories combine by child name. Pen never merges keys, appends instructions, or treats an MCP server map specially. Each tool reads its own project, home, and system configuration. Project instructions stay in the checkout.

Pen's defaults are the same in every repo: `.claude/CLAUDE.md`, `.codex/AGENTS.md`, and the settings that turn off each agent's own approval prompts or sandbox, since the container is the boundary (`.claude/settings.json`, `.codex/config.toml`). A seed file at one of those paths replaces it whole, so a seed `.codex/config.toml` must keep `approval_policy = "never"` and `sandbox_mode = "danger-full-access"` if you want them, and a seed `.claude/settings.json` must keep `permissions.defaultMode`. Pen doesn't add missing keys.

A new seed is empty. Pen creates it on first run and never rewrites an existing one. To use another Git identity in sandbox commits, put a `.gitconfig` in the seed: it wins over the rendered default. Your host `.gitconfig`, signing keys, and credential helpers aren't copied.

### Share files from your home

Select paths in `~/.config/pen/config.toml`. Project config can't set this, and a tool recipe can't opt you in.

```toml
[home]
inherit = [
    ".codex/AGENTS.md",
    ".claude/skills/",
    ".pi/agent/skills/",
    ".bashrc",
]
```

Each entry is a file or directory under your home, written relative to it, with a trailing `/` for a directory. Pen copies it to the same path in each sandbox home. The list is empty by default, so nothing from your home is shared until you choose. Pen rejects absolute paths, empty, `.` and `..` components, duplicates, and entries inside another entry. Every process in every participating repo can read what you select, shells and `pen run` included.

**Select narrow paths.** A selected directory shares everything in it, including files added later, with every repo. A whole application directory can hold credentials, private history, and conversations from unrelated projects. Selecting `.claude/` also shares all Claude Code projects' memory and transcripts with every repo, and `.claude.json` can hold sensitive data. Copying a live database can produce a copy that doesn't work, and Pen can't guarantee that files copied separately form a usable snapshot.

Pen leaves out credentials and its own data, wherever a selection or the seed reaches them: `.docker/`, every `.git` entry, `.claude/.credentials.json`, `.codex/auth.json`, `.local/share/opencode/auth.json`, `.pi/agent/auth.json`, `.config/gh/`, `.ssh/`, `.gnupg/`, `.aws/`, `.netrc`, and Pen's config, state, caches, and sandbox homes. It checks each file by path, by what a link resolves to, and by device and inode, so another spelling of one doesn't get through. Selecting an excluded path is an error. Selecting a directory that holds one, such as `.config/`, copies it without that part. Other files can still contain secrets that Pen doesn't recognize.

Suppose your home has `.codex/AGENTS.md`. Every repo follows it. If you also put `.codex/AGENTS.md` in the seed, the seed's copy wins in every repo. Edit the file inside repo A's sandbox and A keeps its edit while B goes on following the source. Delete the file in A and it stays absent there, even if the source changes. [Reset it](#follow-sources-again) and A follows the source again.

### How updates reach a sandbox home

Pen compares the layers with each repo's home on the host, at a start that finds the repo idle: no session of the repo is running or open, and Docker shows no container of it. Starts while a session runs, and `pen attach`, use the home as it stands, so a refresh waits until every session of the repo, in any worktree, has ended. Close them all and start again. `pen home --explain` says when one is waiting.

For each file a source supplies:

| Situation | What Pen does |
|---|---|
| New source file, nothing in the home | Installs it and records it |
| The home's file still matches what Pen installed | Follows the highest source. If every source has dropped it, removes the unchanged copy |
| An existing file Pen hasn't met | If it matches the winning source, follows it without rewriting it. Otherwise keeps it as the home's own |
| A followed file the home has changed | Keeps it as the home's own override |
| A file the home deleted | Stays deleted, even if a source drops it and brings it back |
| A file the home created at a path a source has | Stays the home's own |
| Anything no source supplies | Left alone |

Pen compares bytes and the owner's executable bit, not timestamps. A save by rename that writes the same bytes still follows. Removing a path from `[home].inherit` or the seed stops further updates, but can't take back what a sandbox already read. A directory the home deleted hides everything a source adds below it until you reset it. A path that is something else in the home, such as a link or a file where a source has a directory, is kept as the home's own, with a warning once, and Pen never follows or opens it.

**An agent can change a settings file at its first launch** without you doing anything, adding its own startup details. From then on the whole file is the home's own, Pen's default settings included. Instructions and skills follow their sources best. Treat settings files as starting copies, and don't expect later host edits to reach them.

An edit made in a sandbox counts as the home's own at the next idle refresh, not when it's made. `pen home --explain` shows it under that refresh.

Ordinary problems with one path, such as an unreadable file, a broken link, a file that changed while Pen copied it, or an unwritable directory, show a warning and leave that path as it was, and the start goes on. A source Pen can't read in full counts as unknown, so Pen neither falls back to a lower layer nor withdraws files that source had. Pen refuses to start a session when it can't use the home or its records safely, for example a home that is a link, or a record it can't trust, and says how to recover: usually to move the record aside.

Concurrent starts in one repo take turns. A second start waits while the first publishes its session, and Ctrl-C stops the wait.

### Follow sources again

`pen home --explain` lists each path Pen manages, the layer it follows, what the home changed or deleted, and a preview of the next refresh. It shows paths only, never contents, and works while sessions run, even with broken config, though then it can show only what Pen last applied. It also warns about what `[home].inherit` can expose.

`pen home reset <path>` takes one path relative to the home (`.codex/AGENTS.md`, not `~/.codex/AGENTS.md`) and puts back what the sources supply: the source's file in place of the home's version, or the deleted file again. If no source has the path any more, it removes the home's copy and forgets it. For a directory the home deleted or replaced, it brings back what's missing and keeps files the home made again or changed, and it says so for each path it keeps. It discards the home's version without asking.

It ends the repo's sessions whose Pen has exited first, as `pen clean` does, and refuses while a session runs or can't be ended, or a container of the repo is left. It takes the project lock exclusive, as `pen clean` does, so it refuses while `pen clean`, `pen sign`, or `pen worktree add` or `remove` runs, and they refuse while it does, as does a new session.

### Existing homes

The first idle start after an upgrade adopts a home that already has files. Files that match a source by bytes and the owner's executable bit follow it from then on, and later changes and withdrawals reach them. Files that differ stay the home's own. Files a source supplies that the home lacks are installed, since Pen can't know what you deleted before. Logins, history, and volumes survive, and Pen doesn't ask for `pen clean`.

Starter files an older Pen copied into your seed still win over files `[home].inherit` selects. If you don't want them, delete them from `~/.config/pen/home/`, then reset the repos' overrides with `pen home reset <path>`, since a copy a repo already holds stays until then.

### What changed from earlier builds

Seed files no longer replace the sandbox's at each start, and Pen no longer merges settings files key by key or owns an MCP server map. Pen no longer applies `.claude.json`'s `mcpServers` from the seed, so the seed skips `.claude.json` and says so. Copy the servers into each sandbox home's `.claude.json` (`pen home` shows where) or add them from inside the sandbox. The seed also skips `.claude/projects/`, since copying it would share every project's memory with every repo. Existing memory in a sandbox home stays where it is.

### Memory and history

Pen imports no memory or history from the host by default, and whatever the agent saves in a sandbox home persists for that repo across sessions. To carry some over once, find the destination with `pen home`, and with no session of the repo running, copy the files you want into it by hand. Pick files the sandbox's version of the tool can read. Pen neither converts them nor keeps them in sync, and the home stays untrusted. Don't select `.claude/` in `[home].inherit` for this: it shares every project's memory with every repo.

### Where each agent looks

See [Home seed](home-seed.md) for how to lay out the seed, link skills and settings you keep elsewhere, the files Pen skips, and the limits on copying. Each agent reads these paths:

| Agent | Instructions | Where its MCP servers go |
|---|---|---|
| Claude Code | `.claude/CLAUDE.md` | `mcpServers` in `.claude.json`, in the sandbox home only |
| Codex | `.codex/AGENTS.md` | `[mcp_servers.<name>]` in `.codex/config.toml` |
| OpenCode | `.config/opencode/AGENTS.md` | `mcp` in `.config/opencode/opencode.json` |
| Pi | `.pi/agent/AGENTS.md` | `.pi/agent/mcp.json` |

Servers in a seed or selected file, such as Codex's `config.toml`, come with the file. Pen doesn't treat them differently from other settings.

## Sandbox home

Run `pen home` in the repo to find its sandbox home on the host. Inside the sandbox, it's `/home/agent`. Linked worktrees and concurrent sessions share logins, transcripts, memory, shell history, and caches such as Go modules and `~/.cargo`. They survive image rebuilds until you run [`pen clean`](reference.md#clean-up), which also removes Pen's records of the home.

`pen home` prints the full path to `~/.local/state/pen/<key>/home/`, where `<key>` is `pen-<directory name>-<hash>`. It works even if your config has errors or the first session hasn't created the directory yet. The command leaves the directory untouched and sends notes and warnings to stderr so scripts can read the path from stdout. Use `pen home --explain` to see which [source each file follows](#agent-config-the-home-seed).

Pen writes into the home from the host, at a start that finds the repo idle, to follow the [home seed and your selected files](#agent-config-the-home-seed). The home is still untrusted. Read or copy files from it on the host, but [treat them as untrusted](limitations.md#the-sandbox-home) because the agent wrote them. Keep host Git, IDEs, and Git-aware shell prompts out of the directory. At session end, and when you run `pen home`, Pen warns about Git repos found by its limited scan of the home and agent config directories.

To run a program named `home` in the sandbox, use `pen run home`.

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

**Check the [limits of protecting files](limitations.md#protected-files) before relying on it.** Pen mounts protected paths at startup. A path the host replaces is briefly unprotected, other spellings of a file's name can get past its mount on macOS, and `--docker` containers can bypass these mounts.

Some project files run code on your machine without asking, such as editor tasks, MCP server lists, and `.envrc`. Use `protect` in user or project config to make them read-only in the sandbox. The agent can still read them, and the files on the host stay yours to edit.

```toml
# .pen/config.toml
protect = [".vscode/", ".mcp.json", ".envrc", ".claude/settings.json"]
```

- A trailing slash marks a directory. A directory is protected whether or not it exists: Pen creates a missing one, empty.
- A file is protected only if it exists. Pen warns about a missing one, which the agent can create. Create it, even empty, to protect it.
- Prefer directories. On macOS, another spelling of a file's name can get past its mount, but not a directory's.
- Paths are literal and relative to the project. They can't reach into `.git` or `.pen/`.
- Adding a path needs no approval, since it only limits the agent.
- `hide` and `replace` take precedence for the same path.

`pen init` turns on the common paths it finds and lists the rest commented out. It leaves out `.claude/settings.local.json`, which Claude Code writes when you choose "don't ask again".

Pen reports what it protected when the session starts. When the session ends, it lists protected paths the agent may have changed: files the session created, paths replaced or removed, files whose content changed, and paths that lost their protection while the session ran. Review each one before your tools use it.

<details>
<summary>Detailed protection rules</summary>

- Pen refuses to start if an entry ending in `/` names a file, or if an entry has a symlink on its way.
- Pen binds each directory above a nested path (`.claude/` for `.claude/settings.json`) over itself, so the agent can't rename it away and recreate the path. Those directories can't be renamed or removed during the session.
- A protected path can't overlap a mount Pen uses to protect Git, including a submodule's checkout. Pen allows up to 1,000 hide, replace, and protect mounts together, counting those directories.

</details>
