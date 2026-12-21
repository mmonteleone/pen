# Home seed

The home seed is a directory of files for the sandbox only, shared across repos. Put instructions, skills, and shell config in `~/.config/pen/home/`. Pen follows them in each repo's [sandbox home](configuration.md#sandbox-home), which is one of [several layers](configuration.md#agent-config-the-home-seed): Pen's defaults, files you select in `[home].inherit`, the seed, and each repo's own edits. A file you edit or delete inside a sandbox stays that way there, and the originals aren't touched.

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

Pen creates an empty seed on first run. Every repo gets Pen's own defaults whether or not the seed has anything: agent instructions, the settings that turn off each agent's own prompts and sandbox, and a `.gitconfig` with your host's global Git name and email when Pen can read them. A seed file at the same path wins whole. Put a `.gitconfig` in the seed for a different identity for agent commits, and keep the settings the defaults carry in any `.codex/config.toml` or `.claude/settings.json` you add. Pen doesn't copy your host `.gitconfig`, signing keys, or credential helpers.

The [settings table](configuration.md#where-each-agent-looks) lists each agent's instruction and MCP paths. MCP servers run inside the sandbox, so use Linux paths and install the programs they need there. Pen merges nothing: a `.codex/config.toml` in the seed brings its `[mcp_servers]` with it, and Pen doesn't carry Claude's server map from the seed (see below). See the [CodeGraph example](tools.md#codegraph), or add software with a [project Dockerfile](configuration.md#extra-software-with-a-dockerfile).

Log in [inside the sandbox](configuration.md#logins-and-api-keys) once per repo. If you supply a token through `[env]` in your user config, every project receives it.

## Link skills and settings

You can link a settings directory you maintain elsewhere instead of keeping a second copy. For example, if you keep shared Claude skills in `~/agent-skills`:

```sh
mkdir -p ~/.config/pen/home/.claude
ln -s ~/agent-skills ~/.config/pen/home/.claude/skills
```

Pen follows permitted links when it stages a private copy of the seed on the host, then updates the sandbox home from that copy and removes it. The sandbox never reaches the originals. The seed directory itself can also be a symlink.

Keep link targets outside projects and other directories sandboxes write. Pen refuses links into known project and worktree directories, sandbox homes, `~/.local/state/pen`, `~/.cache/pen`, and `~/.config/pen` outside the seed. It also refuses links that pass through a symlink in one of those writable directories. Pen checks links inside linked directories too. This prevents an agent from planting a link to your SSH keys for Pen to copy into a later session.

## What gets copied

- Ordinary files and directories, including permitted link targets. FIFOs, sockets, and devices are skipped.
- A seed file is a source, not a replacement. Pen installs it when the sandbox home lacks it, and updates it at a start that finds the repo idle while the sandbox's copy still matches what Pen installed. A file you changed or deleted in a sandbox stays that way there until you run `pen home reset <path>`. If you remove a file from the seed, Pen removes the sandbox's copy of it unless the sandbox changed it or another layer supplies the file. See [how updates reach a sandbox home](configuration.md#how-updates-reach-a-sandbox-home).
- Pen merges no keys, in any file. The agents' settings files (`.claude/settings.json`, `.codex/config.toml`, `.config/opencode/opencode.json`, `.pi/agent/settings.json`) are ordinary files: the seed's copy wins whole where the sandbox hasn't changed its own, and an agent that saves a setting there, as some do at their first launch, makes the file the sandbox's. MCP servers are settings in these files like any other.
- `.claude.json` is skipped, with a warning. Pen no longer applies its `mcpServers` map, and copying the whole file would bring in its other contents. Copy the servers into each sandbox home's `.claude.json` instead (`pen home` shows where). Selecting `.claude.json` in `[home].inherit` copies the host's whole file, which can hold sensitive data.
- `.claude/projects/` is skipped, with a warning, since copying it would share every project's memory with every repo. Memory a sandbox already has stays in its home. See [moving memory by hand](#move-memory-by-hand).
- Known credential paths are skipped: `.claude/.credentials.json`, `.codex/auth.json`, `.local/share/opencode/auth.json`, and `.pi/agent/auth.json`. `.docker/`, `.config/gh/`, `.ssh/`, `.gnupg/`, `.aws/`, `.netrc`, and Pen's own config, state, and caches are skipped too. Other files may contain credentials that Pen doesn't recognize.
- Every entry named `.git`, in any letter case, is skipped at any depth, whether a directory, file, or link. A linked clone can supply skills without copying its Git history and remote URLs into every sandbox home. Pen warns, naming the first skipped entry and counting the rest.

The same skip rules apply to linked files and directories by their paths in the seed, and to files that `[home].inherit` selects. The difference is that only the seed skips `.claude.json` and `.claude/projects/`: a personal selection of either, or of `.claude/`, copies them.

## Move memory by hand

Pen imports no memory or history from the host. What an agent saves in a sandbox home stays for that repo across sessions. To move some once, run `pen home` in the repo to print the destination, and with no session of the repo running copy the files you choose into it. Copy only files the sandbox's version of the tool can read. Pen neither converts them nor keeps them in sync, and the home stays untrusted. Don't select `.claude/` to do this: it shares every project's memory with every repo.

## Seed files you no longer want

A seed file an older Pen made, or any you added, keeps winning over files `[home].inherit` selects. To drop one, delete it from `~/.config/pen/home/`. For each repo whose home already holds a copy that has been changed or has no source left, run `pen home reset <path>`. `pen home --explain` shows what each repo's home follows and what it has changed.

## Warnings and limits

If settings are missing, check the startup warnings, and run `pen home --explain` for what the sandbox follows and which of its files differ. Pen usually skips an item it can't copy and continues. It stops copying after 256 MB or 20,000 files and directories.

If Pen can't make its private copy of the sources, for example on a full disk, it warns and starts the session without refreshing the home. The session won't start if Pen can't use the sandbox home or the records it keeps beside it. It also needs to record the directories used by the link checks. An unreadable record or a lock held for ten seconds stops startup. See [troubleshooting](troubleshooting.md#pen-cant-use-its-record-of-the-sandbox-home).

Pen remembers where sessions ran by path and filesystem identity, so it usually recognizes a project moved within the same volume. Moving it to another volume, or remounting a volume with a different identity, requires a session there to record it again. `pen clean --stale` removes a moved or deleted project's state, including those records. Until a session records the new location, don't use that project's files as link targets for the seed.
