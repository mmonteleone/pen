#!/bin/bash
# Pen's codegraph: runs CodeGraph's launcher with the arguments given. `codegraph serve`
# (the MCP server) only reads an index, so on serve in the session's project (the current
# directory at or below $PROJECT_DIR) it first starts a job in the background that builds
# one where there's none, or rebuilds one CodeGraph says to, and serve loads it on its next
# call. With CODEGRAPH_DIR set (an index of another name) it starts none, and it starts
# none unless PEN_ENCLOSED is exactly 0: Pen sets 1 where another project's open session
# was started in a directory holding this project, whose agent can write in it and so race
# CodeGraph's writes, which go by path and follow symlinks. Anything else (unset, as from
# an older Pen or an MCP client that doesn't pass it on) counts as enclosed. Every other
# command runs the launcher unchanged.
LAUNCHER=@LAUNCHER@

# The job. $1 is the project dir and $2 the directory serve runs in, at or below it, both
# physical paths. It builds and rebuilds only at the project dir, a mount point in the
# agent's container that no other session can swap for a symlink, and writes there only
# through names it makes itself: .codegraph-building.* and .codegraph-old.* dirs from
# mktemp -d (which refuses anything already there), and renames of those to and from
# .codegraph with mv -T, which act on the name and never write through it. A session of a
# project nested in another's shares the project with that session's agent, which could
# plant a symlink at any fixed name, so nothing here opens a fixed name in the project:
# the lock is on the directory, and the build's output and a failed build's record are in
# the container's own /tmp.
index_project() {
  local root=$1 here=$2 dir parent index=$1/.codegraph new old
  # One job per project at a time, across serves and sessions; the kernel drops the lock
  # when its holder dies, so a killed job leaves nothing that blocks the next.
  exec 9<"$root" && flock -n 9 || return 0
  # The index serve uses is the nearest .codegraph/ from where it runs up to the project
  # dir. One below the project dir (a clone in a workspace folder with its own index) is
  # left as it is, and nothing is built at the project dir while serve uses it. The walk
  # ends at / whatever $here is, as each step takes a name off the path.
  dir=$here
  while [ "$dir" != "$root" ] && [ ! -d "$dir/.codegraph" ]; do
    parent=${dir%/*}
    [ -n "$parent" ] && [ "$parent" != "$dir" ] || return 0
    dir=$parent
  done
  [ "$dir" = "$root" ] || return 0
  # Anything at .codegraph but a directory (a file, a FIFO, a symlink, to a directory or
  # not) isn't CodeGraph's to replace, nor this job's.
  if [ -L "$index" ] || { [ -e "$index" ] && [ ! -d "$index" ]; }; then return 0; fi
  if [ ! -e "$index" ]; then
    new=$(build "$root") || return 0
    # mv -T fails, rather than put it inside, where a non-empty .codegraph/ appeared meanwhile
    # (the host's, say); an empty one that appeared meanwhile is replaced.
    mv -T "$new" "$index" 2>/dev/null || rm -rf "$new"
    return 0
  fi
  # Rebuilt only where CodeGraph recommends it (an older extraction engine built it, or
  # frameworks changed) or finds no index in it (an empty or half-built .codegraph/), so an
  # index from a newer CodeGraph is left as it is, and output this doesn't recognize
  # rebuilds nothing.
  "$LAUNCHER" status --json "$root" 2>/dev/null \
    | grep -qF -e '"reindexRecommended":true' -e '"initialized":false' || return 0
  new=$(build "$root") || return 0
  # One exchange where the file system has it; else two renames, and a serve that starts
  # between them finds no index and loads the new one on its next call. A process that
  # has the old index open keeps it until it ends.
  if mv -T --exchange "$new" "$index" 2>/dev/null; then
    rm -rf "$new"
    return 0
  fi
  # The old index goes over an empty dir of a new name. Where the new one can't go in
  # place, the old one goes back; where the index is gone (removed meanwhile), the new one
  # takes its place. Neither is deleted unless something is at the index's path.
  old=$(mktemp -d "$root/.codegraph-old.XXXXXX") || { rm -rf "$new"; return 0; }
  mv -T "$index" "$old" 2>/dev/null
  mv -T "$new" "$index" 2>/dev/null || mv -T "$old" "$index" 2>/dev/null
  if [ -e "$index" ] || [ -L "$index" ]; then rm -rf "$old" "$new"; fi
}

# Builds an index of the project dir $1 in a new .codegraph-building.* dir in it, where
# serve doesn't look, with no daemon (whose socket and pid files would be left in it), and
# prints that dir's path. The build's output goes to a new file in /tmp, deleted once the
# build succeeds. A failed build's output is kept in /tmp/pen-codegraph/, in a file named
# by a hash of the project dir, and while it's there nothing is built in that project
# again: /tmp is the container's, so the next session tries again.
build() {
  local dir=$1 failures=/tmp/pen-codegraph failed new out
  failed=$failures/$(printf '%s' "$dir" | sha256sum | cut -d ' ' -f 1).log
  [ -e "$failed" ] || [ -L "$failed" ] && return 1
  out=$(mktemp /tmp/codegraph-build.XXXXXX) || return 1
  new=$(mktemp -d "$dir/.codegraph-building.XXXXXX") || { rm -f "$out"; return 1; }
  printf 'codegraph init -y %s (codegraph %s)\n' "$dir" "$("$LAUNCHER" --version 2>/dev/null)" >>"$out"
  if (cd "$dir" && CODEGRAPH_DIR=${new##*/} CODEGRAPH_NO_DAEMON=1 exec "$LAUNCHER" init -y .) >>"$out" 2>&1; then
    rm -f "$out" "$new"/daemon.* "$new/writer.pid"
    printf '%s\n' "$new"
    return 0
  fi
  rm -rf "$new"
  # mv -T replaces whatever is at the name rather than writing through it.
  mkdir -p "$failures" && mv -T "$out" "$failed" 2>/dev/null || rm -f "$out"
  return 1
}

if [ "${1-}" = serve ] && [ -z "${CODEGRAPH_DIR-}" ] && [ "${PEN_ENCLOSED-}" = 0 ] \
  && [[ ${PROJECT_DIR-} == /* ]] && root=$(cd "$PROJECT_DIR" 2>/dev/null && pwd -P) && [ "$root" != / ] \
  && here=$(pwd -P 2>/dev/null) && [[ $here/ == "$root"/* ]]; then
  # In a session of its own, with no terminal or pipes, so it outlives an MCP server the
  # agent restarts or kills; it ends with the container. The paths reach it as arguments.
  (
    export -f index_project build
    export LAUNCHER
    exec setsid -f /bin/bash -c 'index_project "$1" "$2"' codegraph-index "$root" "$here"
  ) </dev/null >/dev/null 2>&1
fi
exec "$LAUNCHER" "$@"
