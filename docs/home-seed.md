# Home seed

The home seed is a directory of settings you share across repos. Put instructions, skills, MCP settings, and shell config in `~/.config/pen/home/`. Pen copies them into each repo's [sandbox home](configuration.md#sandbox-home) at startup. Edits inside the sandbox leave the originals alone.

**Include only files you want every sandbox to read.** Broad directories such as `~/.claude` or `~/.config` can contain credentials, IDE lock tokens, and settings that expose host services.

## Add shared settings

Lay out files as they would appear under `~` inside the sandbox. For example:

```text
~/.config/pen/home/
  .gitconfig
  .bash_profile
  .claude/CLAUDE.md
  .codex/AGENTS.md
  .codex/config.toml
```

Pen creates a starter seed on first run. Its `.gitconfig` uses your host's global Git name and email when available. Edit it if you want a different identity for agent commits. It doesn't copy your host `.gitconfig`, signing keys, or credential helpers.

The [settings table](configuration.md#agent-config-the-home-seed) lists each agent's instruction and MCP paths. MCP servers run inside the sandbox, so use Linux paths and install the programs they need there. See the [CodeGraph example](tools.md#codegraph), or add software with a [project Dockerfile](configuration.md#extra-software-with-a-dockerfile).

Log in [inside the sandbox](configuration.md#logins-and-api-keys) once per repo. If you supply a token through `[env]` in your user config, every project receives it.

## Link skills and settings

You can link a settings directory you maintain elsewhere instead of keeping a second copy. For example, if you keep shared Claude skills in `~/agent-skills`:

```sh
mkdir -p ~/.config/pen/home/.claude
ln -s ~/agent-skills ~/.config/pen/home/.claude/skills
```

Pen follows permitted links when it makes a temporary copy of the seed on the host. The container reads that copy through a read-only mount. The seed directory itself can also be a symlink.

Keep link targets outside projects and other directories sandboxes write. Pen refuses links into known project and worktree directories, sandbox homes, `~/.local/state/pen`, `~/.cache/pen`, and `~/.config/pen` outside the seed. It also refuses links that pass through a symlink in one of those writable directories. Pen checks links inside linked directories too. This prevents an agent from planting a link to your SSH keys for Pen to copy into a later session.

## What gets copied

- Ordinary files and directories, including permitted link targets. FIFOs, sockets, and devices are skipped.
- Seed files replace matching sandbox files at each start. If you remove one from the seed, its last sandbox copy stays until you delete it inside the sandbox.
- The agents' settings files are merged rather than replaced, since the agents save their own choices there: `.claude/settings.json`, `.codex/config.toml`, `.config/opencode/opencode.json`, and `.pi/agent/settings.json`. At each start the seed's keys win, key by key at any depth, and arrays are replaced whole. Keys the seed doesn't name keep the sandbox's values, so a theme or model you choose inside the sandbox lasts. So do settings the agent adds for itself, such as hooks or `env`, in later sessions of the repo. To clear one from the seed, give it `null` in a JSON file (`"hooks": null`): an empty object changes nothing. TOML has no null, so a Codex setting can only be overridden with another value.
- The seed owns the MCP server map in Codex's `mcp_servers` and OpenCode's `mcp` whole, as it does Claude's `mcpServers`. A server added inside the sandbox is removed at the next start, even when the seed's file names none (as the starter `.codex/config.toml` doesn't). Add servers you want to keep to the seed.
- A seed copy that isn't plain JSON or valid TOML, such as an `opencode.json` with comments, replaces the sandbox's copy as other files do, with a warning. A merged `config.toml` doesn't keep comments.
- For Claude's `.claude.json`, Pen replaces the `mcpServers` map and leaves other fields, including login state, alone.
- Known credential paths are skipped: `.claude/.credentials.json`, `.codex/auth.json`, `.local/share/opencode/auth.json`, and `.pi/agent/auth.json`. `.docker/` is skipped too. Other files may contain credentials that Pen doesn't recognize.
- Every entry named `.git`, in any letter case, is skipped at any depth, whether a directory, file, or link. A linked clone can supply skills without copying its Git history and remote URLs into every sandbox home. Pen warns, naming the first skipped entry and counting the rest.
- From `.claude/projects/`, Pen copies only the directories for the current checkout and its main checkout. This includes Claude Code's auto memory shared across worktrees, without bringing in other projects' memory.

The same skip rules apply to linked files and directories by their paths in the seed.

<details>
<summary>Claude project directory names</summary>

Pen uses Claude Code's directory naming rule: each UTF-16 code unit other than an ASCII letter or digit becomes `-`, so an emoji contributes two dashes. Names over 200 units are cut to 200, then get `-` and a hash of the full path. On macOS, Pen normalizes the path to Unicode NFC first. On Linux, it uses the path as it is. A path not already in NFC won't match Claude's normalized directory name.

</details>

## Warnings and limits

If settings are missing, check the startup warnings. Pen usually skips an item it can't copy and continues. It stops copying after 256 MB or 20,000 files and directories.

The session won't start if Pen can't create its copy of the seed, for example on a full disk. It also needs to record the directories used by the link checks. An unreadable record or a lock held for ten seconds stops startup.

Pen remembers where sessions ran by path and filesystem identity, so it usually recognizes a project moved within the same volume. Moving it to another volume, or remounting a volume with a different identity, requires a session there to record it again. `pen clean --stale` removes a moved or deleted project's state, including those records. Until a session records the new location, don't use that project's files as link targets for the seed.
