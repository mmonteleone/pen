#!/bin/bash
# Installs the newest CodeGraph release of the major version given (1) with the base's
# npm (/usr/local/bin), into /opt/pen/codegraph, without running package scripts: it
# needs none. npm checks each package against the registry's integrity hash, and any
# failure fails the build.
#
# The package's own bin (npm-shim.js) needs a Node on PATH and falls back to downloading
# from GitHub when the platform package is missing. The platform package
# (@colbymchenry/codegraph-linux-<arch>) bundles its own Node and app, and its
# bin/codegraph is a sh launcher that resolves symlinks to find them, so it runs
# standalone, with no shim and no use of the base's Node at run time.
#
# /usr/local/bin/codegraph is a wrapper that runs that launcher by its path. On `codegraph
# serve` in a session's project it first starts a background job that builds the index
# serve reads, or rebuilds one an older CodeGraph built (see the wrapper's comments).
set -euo pipefail

PACKAGE=@colbymchenry/codegraph
PREFIX=/opt/pen/codegraph
NODE=/usr/local/bin/node
NPM=/usr/local/bin/npm

[ $# -eq 1 ] || { echo "codegraph: one version at a time" >&2; exit 1; }
v=$1
[[ $v =~ ^[1-9][0-9]*$ ]] || { echo "codegraph: \"$v\" isn't a major version" >&2; exit 1; }
[ -x "$NODE" ] && [ -x "$NPM" ] || { echo "codegraph: the base image has no $NODE and $NPM" >&2; exit 1; }

# A throwaway HOME and TMPDIR for the install and the check: npm's cache, Node's compile
# cache and what CodeGraph writes on its first run go there, so they leave nothing in
# the image.
check_home=$(mktemp -d /root/pen-check.XXXXXX)
mkdir "$check_home/home" "$check_home/tmp"
run() { env HOME="$check_home/home" TMPDIR="$check_home/tmp" NPM_CONFIG_UPDATE_NOTIFIER=false "$@"; }

run "$NODE" "$NPM" install -g --prefix "$PREFIX" --ignore-scripts --no-fund --no-audit "$PACKAGE@$v"

main="$PREFIX/lib/node_modules/$PACKAGE"
platform="$PACKAGE-$(run "$NODE" -p 'process.platform + "-" + process.arch')"
launcher=$(run "$NODE" -p 'require.resolve(process.argv[1] + "/bin/codegraph", { paths: [process.argv[2]] })' "$platform" "$main") \
  || { echo "codegraph: $platform didn't install" >&2; exit 1; }
[ -x "$launcher" ] || { echo "codegraph: $launcher isn't executable" >&2; exit 1; }

# Written from a quoted heredoc, so nothing in it is expanded here; then the launcher's
# path, escaped with %q, goes in place of the marker on its LAUNCHER line.
wrapper=$(cat <<'EOF'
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
    # mv -T fails, rather than put it inside, where a .codegraph/ appeared meanwhile (the
    # host's, say).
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
EOF
)
rm -f /usr/local/bin/codegraph
printf '%s\n' "${wrapper/@LAUNCHER@/"$(printf %q "$launcher")"}" >/usr/local/bin/codegraph
chmod 0755 /usr/local/bin/codegraph

installed=$(run PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin codegraph --version)
rm -rf "$check_home"
[[ $installed =~ ^$v\.[0-9]+\.[0-9]+$ ]] || { echo "codegraph: installed \"$installed\", not a $v.x release" >&2; exit 1; }
echo "codegraph $installed"
