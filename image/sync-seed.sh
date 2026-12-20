#!/bin/bash
# Seed files are user-owned policy. Files absent from the seed stay in the
# sandbox home, so logins, history and runtime state survive. Removing a seed file
# stops managing it; it does not delete the sandbox copy.
set -euo pipefail
# The seed is the copy pen staged on the host, which already holds only this
# project's .claude/projects/<slug> dirs (Claude Code's own slug rule, which a
# byte-wise sed would get wrong for non-ASCII paths). It takes two arguments, the
# seed and the home; a third is ignored.
seed=$1 home=$2
warn() { echo "pen-entrypoint: $*" >&2; }
[ -d "$seed" ] || exit 0

shopt -s dotglob nullglob
case ${BASH_SOURCE[0]} in
  */*) merger=${BASH_SOURCE[0]%/*}/merge-settings.py ;;
  *) merger=./merge-settings.py ;;
esac
# Ubuntu's own Python, whatever a project or tool puts first on PATH: TOML
# merges need 3.11. Tests point it at another.
python=${PEN_SEED_PYTHON:-/usr/bin/python3}

# The agents' settings files, which they also save their own choices to. These
# are merged key by key rather than replaced, so the seed's keys win and the
# sandbox's others stay. Prints the format, then the key the seed owns whole
# (its MCP server map), if any.
merged_settings() {
  case $1 in
    .claude/settings.json | .pi/agent/settings.json) echo json ;;
    .config/opencode/opencode.json) echo json mcp ;;
    .codex/config.toml) echo toml mcp_servers ;;
    *) return 1 ;;
  esac
}

# Replaced rather than written through, so a symlink there isn't followed.
replace_file() {
  { rm -f -- "$2" && cp -- "$1" "$2"; } || warn "couldn't copy $3 from the home seed"
}

# Merges seed file $1 into the sandbox's $2, by format $4 and owned key $5.
# The merger reads and replaces $2 itself, never through a symlink (another
# session's agent can swap one in as this runs), and writes the seed's copy
# where the sandbox has none it can merge. One it can't merge at all is
# replaced as other seed files are.
merge_file() {
  local from=$1 to=$2 rel=$3 status=0 label=${4/json/JSON}
  label=${label/toml/TOML}
  # The session's env is the user's [env], which can name files the agent
  # made: a TZ naming a FIFO would hold the start in Python's tzset. The merger
  # needs none of it (PATH is kept only for a PEN_SEED_PYTHON without a /).
  /usr/bin/env -i PATH="$PATH" "$python" -I "$merger" "$4" "$from" "$to" ${5:+"$5"} || status=$?
  case $status in
    0) return 0 ;;
    10) warn "couldn't merge $rel from the home seed, whose copy isn't $label settings: replacing it" ;;
    *) warn "couldn't merge $rel from the home seed: replacing it" ;;
  esac
  replace_file "$from" "$to" "$rel"
}

# The sandbox home is agent-writable: a target that's a symlink is never
# followed, so the sync can't write outside $HOME. A seed directory whose
# target is anything but a real directory is skipped with a warning.
copy_tree() {
  local from=$1 to=$2 rel=$3 e name path merge
  if [ -L "$to" ] || { [ -e "$to" ] && [ ! -d "$to" ]; }; then
    warn "skipping $rel from the home seed: it's a directory there but not in this sandbox's home"
    return 0
  fi
  if ! mkdir -p -- "$to"; then
    warn "couldn't create $rel from the home seed"
    return 0
  fi
  for e in "$from"/*; do
    name=${e##*/}
    path=${rel:+$rel/}$name
    case "$path" in
      .claude.json | .claude/.credentials.json | .codex/auth.json | \
      .local/share/opencode/auth.json | .pi/agent/auth.json | .docker) continue ;;
    esac
    if [ -d "$e" ]; then
      copy_tree "$e" "$to/$name" "$path"
    else
      if [ -d "$to/$name" ] && [ ! -L "$to/$name" ]; then
        warn "skipping $path from the home seed: it's a directory in this sandbox's home"
        continue
      fi
      if merge=$(merged_settings "$path"); then
        # Split into the format and the owned key on purpose.
        # shellcheck disable=SC2086
        merge_file "$e" "$to/$name" "$path" $merge
      else
        replace_file "$e" "$to/$name" "$path"
      fi
    fi
  done
}
copy_tree "$seed" "$home" ""

# Claude mixes user MCP settings with login/runtime state in one file.
# The seed owns the entire mcpServers map; every other field stays local.
if [ -f "$seed/.claude.json" ]; then
  cfg=$home/.claude.json
  if ! jq -e 'type == "object" and ((.mcpServers // {}) | type == "object")' "$seed/.claude.json" >/dev/null 2>&1; then
    warn "the home seed's .claude.json must contain an object with an mcpServers object"
  elif [ -e "$cfg" ] && ! jq -e 'type == "object"' "$cfg" >/dev/null 2>&1; then
    warn "~/.claude.json isn't a JSON object: keeping it unchanged"
  elif [ -e "$cfg" ] && jq -e --slurpfile s "$seed/.claude.json" \
      '.mcpServers == ($s[0].mcpServers // {})' "$cfg" >/dev/null 2>&1; then
    :
  else
    if tmp=$(mktemp "$cfg.pen.XXXXXX") \
        && { [ -e "$cfg" ] && cat -- "$cfg" || echo '{}'; } \
          | jq --slurpfile s "$seed/.claude.json" '.mcpServers = ($s[0].mcpServers // {})' >"$tmp" \
        && mv -f -- "$tmp" "$cfg"; then
      :
    else
      rm -f -- "${tmp:-}"
      warn "couldn't apply the home seed's mcpServers to ~/.claude.json"
    fi
  fi
fi
