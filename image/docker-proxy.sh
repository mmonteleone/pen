#!/bin/bash
set -euo pipefail
warn() { echo "pen-entrypoint: $*" >&2; }

# Docker sessions only (PEN_DOCKER=1, set by the session's compose override):
# containers and build steps inside dind can't resolve "proxy", but reach its
# IP through dind's NAT. The docker client passes config.json's proxies into
# every container and build: the entry keyed by its daemon's host, exactly as
# DOCKER_HOST gives it, or else "default". The home, so config.json, is shared
# by the repo's dirs, whose docker sessions can run at once, each with its own
# proxy IP. Each dir's daemon has a host of its own (tcp://dind-<hash of the
# dir>:2375), and a dir runs one docker session at a time, so each session
# writes only its daemon's entry, under a lock on ~/.docker. Other entries,
# "default" included, are left alone: they never apply to this daemon. Other
# sessions never write the file. The Docker CLI's own writes to config.json
# (docker login, say) don't take this lock, so a rare race can drop a session's
# proxy entry until that session restarts.

# Writes $2 as the proxy of the daemon at $1. The caller holds the lock.
set_proxy() {
  local cfg=$HOME/.docker/config.json tmp
  if [ -e "$cfg" ] && ! jq -e 'type == "object"' "$cfg" >/dev/null 2>&1; then
    warn "~/.docker/config.json isn't a JSON object: not setting the proxy for containers inside Docker"
    return 0
  fi
  if tmp=$(mktemp "$cfg.pen.XXXXXX") \
      && { [ -e "$cfg" ] && cat -- "$cfg" || echo '{}'; } \
        | jq --arg h "$1" --arg u "$2" \
          '.proxies[$h] = {httpProxy: $u, httpsProxy: $u, noProxy: "localhost,127.0.0.1"}' >"$tmp" \
      && mv -f -- "$tmp" "$cfg"; then
    :
  else
    rm -f -- "${tmp:-}"
    warn "couldn't write the proxy into ~/.docker/config.json: containers inside Docker won't reach the network"
  fi
}

if [ "${PEN_DOCKER:-}" = 1 ]; then
  host=${DOCKER_HOST:-}
  ip=$(getent ahostsv4 proxy | awk 'NR == 1 { print $1 }') || ip=
  if [ -z "$ip" ]; then
    warn "couldn't resolve the proxy: containers inside Docker won't reach the network"
  elif [ -z "$host" ]; then
    warn "DOCKER_HOST isn't set: not setting the proxy for containers inside Docker"
  elif ! mkdir -p "$HOME/.docker"; then
    warn "couldn't create ~/.docker: containers inside Docker won't reach the network"
  elif ! ( { exec 9<"$HOME/.docker"; } 2>/dev/null && flock -w 10 9 && set_proxy "$host" "http://$ip:3128"); then
    warn "couldn't lock ~/.docker: containers inside Docker won't reach the network"
  fi
fi
