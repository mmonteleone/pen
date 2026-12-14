# Home seed

Use `~/.config/pen/home/` for instructions, skills, MCP settings, and shell config you want in every repo's sandbox. It saves configuring each agent separately without sharing your whole host home directory.

Pen copies settings from the seed into each repo's [sandbox home](configuration.md#sandbox-home), where the agent keeps its logins, transcripts, history, and caches.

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

Log in [inside the sandbox](configuration.md#logins-and-api-keys), or supply tokens through `[env]` in your user config.

## Link skills and settings

You can link a settings directory you maintain elsewhere instead of keeping a second copy. For example, if you keep shared Claude skills in `~/agent-skills`:

```sh
mkdir -p ~/.config/pen/home/.claude
ln -s ~/agent-skills ~/.config/pen/home/.claude/skills
```

Before starting, Pen copies the seed on the host and follows permitted links. It mounts that copy read-only, then copies the settings into the sandbox home from inside the container. The agent can't edit the originals. The seed directory itself can also be a symlink.

Keep link targets outside projects and other directories sandboxes write. Pen refuses links into known project and worktree directories, sandbox homes, `~/.local/state/pen`, `~/.cache/pen`, and `~/.config/pen` outside the seed. It also refuses links that pass through a symlink in one of those writable directories. These rules apply inside linked directories too: otherwise an agent could plant a link to your SSH keys and have Pen copy them into a later session.

Don't copy or link broad directories such as `~/.claude` or `~/.config`: they may hold credentials, IDE lock tokens, or settings that expose host services. Include only the instructions, skills, and settings you intend every sandbox to receive.

## What gets copied

- Ordinary files and directories, including permitted link targets. FIFOs, sockets, and devices are skipped.
- Seed files replace matching sandbox files at each start. If you remove one from the seed, its last sandbox copy stays until you delete it inside the sandbox.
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

If Pen can't copy part of the seed, it usually warns, skips that item, and starts the session with what it could copy. It stops copying after 256 MB or 20,000 files and directories. Check the startup warnings if settings are missing.

The session won't start if Pen can't create its copy of the seed, for example on a full disk. It also needs to record the directories used by the link checks. An unreadable record or a lock held for ten seconds stops startup.

Pen remembers where sessions ran by path and filesystem identity, so it usually recognizes a project moved within the same volume. Moving it to another volume, or remounting a volume with a different identity, requires a session there to record it again. `pen clean --stale` removes a moved or deleted project's state, including those records. Until a session records the new location, don't use that project's files as link targets for the seed.
