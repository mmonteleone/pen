# Sandbox home

Each repo has one home directory for its sandboxes, separate from your own. Pen keeps it in an ordinary directory on your machine:

| In the sandbox | On your machine |
|---|---|
| `~`, which is `/home/agent` | `~/.local/state/pen/<key>/home/` |

Run `pen home` in the repo to print the full path. Logins, transcripts, agent memory, shell history, and tool caches are all saved there. They last between sessions and through image rebuilds, and the repo's linked worktrees share them. To start over with an empty home, run [`pen clean`](reference.md#clean-up).

**[Treat the home as untrusted](limitations.md#the-sandbox-home), because the agent can write anything in it.** Keep host Git, IDEs, and Git-aware shell prompts out of the directory.

- [Where its files come from](#where-its-files-come-from): [the home seed](#the-home-seed), [your own home](#your-own-home), [Pen's defaults](#pens-defaults), [where each agent looks](#where-each-agent-looks), [what Pen leaves out](#what-pen-leaves-out)
- [How updates reach a repo](#how-updates-reach-a-repo): [see what a repo uses](#see-what-a-repo-uses), [go back to the shared version](#go-back-to-the-shared-version)
- [Carry over memory and history](#carry-over-memory-and-history)
- [Links and limits](#links-and-limits)

## Where its files come from

Pen copies files into the home from three places. If more than one has the same file, the highest in this table wins:

| Source | Use it for |
|---|---|
| 1. The home seed, `~/.config/pen/home/` | Files only sandboxes should see, or a different version of one of yours |
| 2. Your own home, for the paths you list in `[home].inherit` | Instructions, skills, and dotfiles you already use on the host |
| 3. Pen's defaults, built in | Agent instructions, permission settings, and a Git identity |

For example, sandboxes get Pen's `.claude/CLAUDE.md` until you list your own in `[home].inherit`. If you also put one in the seed, they get that one.

The first two start out empty, so you only need them once you have something to share. Copies go one way, and nothing a sandbox does changes the source. Once a sandbox changes its copy, [that repo keeps its own version](#how-updates-reach-a-repo).

**Every process in every repo's sandbox can read what you share**, so pick single files and small directories. Sharing all of `.claude/`, for example, gives every repo the memory and transcripts of all your Claude Code projects.

### The home seed

Put files in `~/.config/pen/home/`, laid out as they should appear under `~` in the sandbox. Pen creates the directory empty on first run.

```text
~/.config/pen/home/
  .gitconfig
  .bash_profile
  .claude/CLAUDE.md
  .codex/config.toml
```

You can link to a directory you maintain elsewhere instead of keeping a second copy. For example, if your shared Claude skills live in `~/agent-skills`:

```sh
mkdir -p ~/.config/pen/home/.claude
ln -s ~/agent-skills ~/.config/pen/home/.claude/skills
```

### Your own home

List the files and directories to share in your user config:

```toml
# ~/.config/pen/config.toml
[home]
inherit = [
    ".codex/AGENTS.md",
    ".claude/skills/",
    ".bashrc",
]
```

Write each path relative to your home directory, with a trailing `/` for a directory. Pen copies it to the same place in each sandbox home. Wildcards aren't supported.

Pen skips paths you don't have, so you can use the same list on several machines. It follows symlinks, [with some exceptions](#links-and-limits), so files managed from a dotfiles directory work too. A directory also shares files you add to it later.

Only your user config can set this. A project's `.pen/config.toml` can't ask for files from your home.

### Pen's defaults

| File | What it does |
|---|---|
| `.claude/CLAUDE.md`, `.codex/AGENTS.md` | Explain the sandbox to the agent. For example, they tell it to ask you about a blocked domain instead of working around it. |
| `.claude/settings.json`, `.codex/config.toml` | Turn off the agent's permission prompts, along with Codex's own sandbox, which doesn't work inside Pen's. |
| `.gitconfig` | Sets the author of sandbox commits. Pen copied your global Git name and email when it first ran, and doesn't pick up later changes. It has no signing keys or credential helpers. |

**If you share a file at one of these paths, it replaces Pen's whole file.** Pen never merges contents, so carry over the parts you still need:

- **Instructions:** copy what you want from [Pen's version](../templates/home-defaults/.claude/CLAUDE.md), which is the same for both agents.
- **`.claude/settings.json`:** keep `permissions.defaultMode` and `skipDangerousModePermissionPrompt` from [Pen's version](../templates/home-defaults/.claude/settings.json), or Claude Code starts asking for permission.
- **`.codex/config.toml`:** keep `approval_policy = "never"` and `sandbox_mode = "danger-full-access"`.

To change the author of agent commits, put your own `.gitconfig` in the seed.

### Where each agent looks

| Agent | Instructions | MCP servers |
|---|---|---|
| Claude Code | `.claude/CLAUDE.md` | `mcpServers` in `.claude.json`, [set up in each repo](#what-pen-leaves-out) |
| Codex | `.codex/AGENTS.md` | `[mcp_servers.<name>]` in `.codex/config.toml` |
| OpenCode | `.config/opencode/AGENTS.md` | `mcp` in `.config/opencode/opencode.json` |
| Pi | `.pi/agent/AGENTS.md` | `.pi/agent/mcp.json` |

MCP servers run inside the sandbox. Use Linux paths, and add any programs they need as a [tool](tools.md) or with a [project Dockerfile](configuration.md#extra-software-with-a-dockerfile). [CodeGraph](tools.md#codegraph) is a worked example for Claude Code and Codex.

### What Pen leaves out

Pen never copies the following, even when you share a directory that contains them:

- `.ssh/`, `.gnupg/`, `.aws/`, `.netrc`, `.docker/`, and `.config/gh/`
- the agents' login files: `.claude/.credentials.json`, `.codex/auth.json`, `.local/share/opencode/auth.json`, and `.pi/agent/auth.json`
- anything named `.git`, so a cloned skills repo comes without its history
- Pen's own config, state, and caches

If `[home].inherit` names one of these directly, sessions won't start until you remove it. **Other files can still hold secrets that Pen doesn't recognize.**

Pen also skips two paths in the seed, with a warning. `.claude/projects/` holds every project's memory. `.claude.json` mixes MCP servers with login state and other private data, so add Claude's servers in each repo with `pen claude mcp add --scope user …`. Selecting either path in `[home].inherit` does copy it, private data included.

## How updates reach a repo

When you change a shared file, each repo picks it up the next time you start a session there with no others open in any of its worktrees. Starting beside a running session, or using `pen attach`, leaves the home as it is.

**Once a sandbox changes or deletes its copy, that repo keeps its own version** until you [reset it](#go-back-to-the-shared-version). Other repos keep following yours. If you stop sharing a file, Pen removes the copies that sandboxes haven't changed.

Instructions and skills usually keep following. Settings files often don't, because an agent may save to its own at first launch, and from then on the repo keeps that whole file. Treat shared settings as a starting point.

<details>
<summary>How Pen decides, file by file</summary>

Pen checks each file that your home, the seed, or its defaults supply.

| In the sandbox home | What Pen does |
|---|---|
| No such file | Copies it in |
| The copy Pen made, unchanged | Updates it, or removes it once nothing supplies it |
| A copy the sandbox changed | Keeps it |
| Nothing, because the sandbox deleted it | Leaves it deleted, even if the source changes |
| A file Pen didn't put there | Follows the shared file if the two are identical, and otherwise keeps it |
| A link, or a directory where you share a file | Keeps it, warns once, and never opens it |

A file counts as changed if its contents or its executable bit differ. Timestamps don't matter. When a sandbox deletes a whole directory, files you add to that directory later don't appear either.

If Pen can't read a shared file, update a path, or make its temporary copies, it warns, leaves those paths as they are, and starts the session.

</details>

### See what a repo uses

```sh
pen home --explain
```

This lists each file Pen manages in the repo's home, where it comes from, what the sandbox changed, and what the next update would do. For example, after an agent edits its instructions and deletes `.bashrc`:

```text
MANAGED PATHS
  .bashrc             deleted in the home, kept deleted until reset (from your home)
  .codex/AGENTS.md    changed in the home, kept until reset (from your home)
  .codex/config.toml  follows Pen's defaults
```

It shows paths and never file contents, changes nothing, and works while sessions run.

### Go back to the shared version

```sh
pen home reset .codex/AGENTS.md
```

End the repo's sessions first, then give the path as `pen home --explain` prints it, without `~/`. **Pen discards the sandbox's version without asking.** A file the sandbox deleted comes back, and one that nothing supplies any more is removed.

Resetting a directory the sandbox deleted or replaced brings back what's missing. Files the sandbox changed or created there stay, and Pen names the ones it keeps.

## Carry over memory and history

Pen brings in no memory or history from the host. What an agent saves in one repo's home stays with that repo.

To carry some over, end the repo's sessions and copy the files you want into the directory `pen home` prints. Pen neither converts them nor keeps them in sync, so choose files that the sandbox's version of the agent can read.

## Links and limits

**Links.** Pen refuses to follow a link into a directory that sandboxes write: a project or worktree you've used with Pen, a sandbox home, or Pen's state and caches. Otherwise an agent could plant a link to your SSH keys and have Pen copy them into a later session. This includes a dotfiles repo you've run Pen in. Links inside linked directories get the same check.

**Size.** Pen copies up to 256 MB or 20,000 files and directories from your home, and the same from the seed. It warns and stops there. FIFOs, sockets, and devices are skipped.

**Live databases.** A copy of a file that a running program is writing may not work.

<details>
<summary>Moved projects and link checks</summary>

Pen remembers where sessions ran by path and filesystem identity, so it usually recognizes a project moved within the same volume. After you move one to another volume, or remount a volume that gets a new identity, Pen needs a session there to record it again. `pen clean --stale` removes the records of moved and deleted projects. Until a session records the new location, don't share links into that project.

</details>

If a session won't start because of the home or Pen's records of it, see [troubleshooting](troubleshooting.md#pen-cant-use-its-record-of-the-sandbox-home).
