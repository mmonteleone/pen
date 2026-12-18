#!/bin/bash -p
# Pen entrypoint. One script, run in several modes.
#
# A session's start (compose run; this script is PID 1), run twice:
#   1. as root (with only CHOWN, SETUID, SETGID, SETPCAP): create the runtime
#      user from PEN_UID/PEN_GID, fix ownership of the home and NuGet mounts,
#      create /run/pen/attach (root's) and /run/pen/state (the agent's), then
#      drop privileges (drop_privileges) and re-run this script under tini;
#      Under rootless Docker (PEN_UID=0), the host user *is* container root:
#      no user is created, and the agent stays UID 0 with every capability
#      cleared and the securebits locked so UID 0 never regains any;
#   2. as agent: copy the home seed into $HOME, merge the seed's mcpServers
#      into ~/.claude.json, wait for the session's proxy to protect each path
#      PEN_PROTECT lists, to mount its git filter at each path PEN_GIT_FILTER
#      lists and to accept a connection, in
#      docker sessions point ~/.docker/config.json's proxies at it, write
#      /run/pen/state/ready, then run
#      "$@" as a child. Once it exits, write /run/pen/state/ending and wait
#      while attached processes are still running (end_wait), then exit with
#      the agent's status, which stops the container.
#
# Into a running session, through docker exec -u 0 /usr/local/bin/pen-entrypoint
# (never PID 1; by its full path, since docker exec looks a bare name up on
# the container's PATH, which the user's [env] can set):
#   --attach ID -- CMD...  wait for ready, register ID in /run/pen/attach with
#                          the PID and start time of the process that becomes
#                          CMD's tini, refuse once the session is ending, then
#                          drop privileges as the start does and run CMD under
#                          that tini;
#   --signal ID SIGNAL     drop privileges, then send SIGNAL (INT, QUIT, TERM or
#                          HUP) to attach ID's tini, which passes it on to CMD's
#                          process group; exits 3 if ID hasn't registered (yet);
#   --stop-agent           create /run/pen/agent-stopped (stop_marker), then
#                          drop privileges and send HUP to the agent's process
#                          group (step 2 and the agent), leaving attached
#                          processes running.
set -euo pipefail

die() { echo "pen-entrypoint: $*" >&2; exit 1; }

# A tmpfs from compose.yaml, on the agent only. A registration in attach/ is
# <ID>.pid: the PID and start time of the attach's process, which becomes its
# tini through exec. A PID with that start time names that process and no
# other, so a registration counts exactly as long as its tini runs. Root owns
# attach/ and its files, so the agent can't add, change or remove them. Under
# rootless Docker, where both are UID 0, it can, but a registration counts
# only if it names a process whose parent is outside the container (PPid 0),
# as a docker exec process's is and a process the agent starts normally isn't,
# since those descend from PID 1, and that's in this container's cgroup, as
# docker exec processes are and the proxy's aren't: the proxy container shares
# this PID namespace, and its processes, docker exec ones included, have PPid 0
# here too. The check doesn't stop an agent that ptraces
# an attach's tini (the same user after the drop): it can keep that attach
# running after its command exits or, under rootless Docker, start a process
# with PPid 0 through it (CLONE_PARENT). So a ptracing agent can hold the end
# wait, which INT or a second stop still ends. Since it owns them there,
# nothing root runs opens a path in /run/pen in a way a FIFO put there could
# block, and root writes only files it creates. The agent owns state/, with
# 0711 so root, which has no CAP_DAC_OVERRIDE here, can test for ready and
# ending.
attach_dir=/run/pen/attach
state_dir=/run/pen/state
registry_lock=/run/pen/attach.lock
# Created by --stop-agent as root before it sends its HUP, so a HUP the agent
# phase gets while it exists may be the owner's stop. Root owns /run/pen, so
# the agent can't create it. Under rootless Docker it can, but that only lets
# it merge two of its own hangups into one stop, and it can end the agent and
# the attached processes itself anyway.
stop_marker=/run/pen/agent-stopped

usage="usage: pen-entrypoint --attach ID -- COMMAND [ARG...] | --signal ID INT|QUIT|TERM|HUP | --stop-agent"

is_id() { [[ $1 =~ ^[a-z0-9-]+$ ]]; }

is_forwarded_signal() { case $1 in INT | QUIT | TERM | HUP) ;; *) return 1 ;; esac; }

# Reads process $1's stat into proc_state, proc_parent (its parent's PID, 0
# for a parent outside the container), proc_group (its process group) and
# proc_start (its start time, in clock ticks since boot). Fails if there's no
# such process. The command name, field 2, is in parentheses and may hold
# spaces and parentheses, so the fields are counted after its last ')'.
read_stat() {
  local stat fields
  { read -r stat <"/proc/$1/stat"; } 2>/dev/null || return 1
  read -r -a fields <<<"${stat##*) }"
  proc_state=${fields[0]:-} proc_parent=${fields[1]:-} proc_group=${fields[2]:-} proc_start=${fields[19]:-}
  [ -n "$proc_start" ]
}

# Succeeds if process $1 is in this container's cgroup, the one PID 1 is in.
# A process of the proxy container, which shares this PID namespace, is in
# that container's cgroup instead. Fails if either can't be read. This holds
# only where Docker gives each container a cgroup of its own, as rootful
# Docker does, and rootless Docker with cgroup v2 delegation. Rootless Docker
# without it (as on cgroup v1) leaves both containers in one, so the proxy's
# processes pass too. The agent can write attach/ there, as under any rootless
# Docker, and by registering one of them it can hold the end wait, as a
# ptracing agent can anyway; INT or a second stop still ends it.
in_own_cgroup() {
  local own theirs
  own=$(<"/proc/1/cgroup") && theirs=$(<"/proc/$1/cgroup") || return 1
  [ -n "$own" ] && [ "$own" = "$theirs" ]
} 2>/dev/null

# Succeeds if registration file $1 names a running attach, whose PID it sets
# in registered_pid: the PID it holds still has the start time it holds, and
# is a docker exec process of this container (PPid 0, in its cgroup, and not
# PID 1, whose parent is outside the container too). A missing or garbled
# file, anything but a regular file, an attach that has exited (or is a
# zombie), its PID reused by another process, a process the agent started or
# one of the proxy container's doesn't count. Reads only, without following a
# link or waiting on a FIFO, so it never creates a file or blocks.
is_running() {
  local text pid="" start=""
  registered_pid=""
  [ -f "$1" ] && [ ! -L "$1" ] || return 1
  text=$(dd if="$1" iflag=nonblock,nofollow bs=64 count=1 status=none 2>/dev/null) || return 1
  read -r pid start <<<"$text" || :
  [[ $pid =~ ^[1-9][0-9]*$ && $start =~ ^[0-9]+$ ]] && [ "$pid" != 1 ] || return 1
  read_stat "$pid" && [ "$proc_state" != Z ] && [ "$proc_start" = "$start" ] && [ "$proc_parent" = 0 ] || return 1
  in_own_cgroup "$pid" || return 1
  registered_pid=$pid
}

# Sets started_shellopts and started_bashopts to SHELLOPTS and BASHOPTS as
# this script was started with, leaving each unset if it wasn't. bash -p (the
# #! line) ignores both and, when they're in its env, exports its own options
# in their place, so they're read from the env the kernel gave this process,
# which /proc/$$/environ still holds.
read_started_options() {
  local entry
  unset -v started_shellopts started_bashopts
  while IFS= read -r -d '' entry; do
    case $entry in
      SHELLOPTS=*) started_shellopts=${entry#*=} ;;
      BASHOPTS=*) started_bashopts=${entry#*=} ;;
    esac
  done <"/proc/$$/environ"
}

# Root runs only the image's programs, from a fixed PATH, without any of the
# variables that have bash or glibc load other code: bash -p ignores BASH_ENV,
# ENV, SHELLOPTS, BASHOPTS and functions in the env, and this unsets the rest
# (glibc's own list for setuid programs without its malloc tuning, plus every
# LD_ variable, TZ, PATH, BASH_ENV and ENV). TZ can name a tzfile, which glibc
# reads whenever a program converts a time, as useradd does to log. It keeps
# them in agent_env, which drop_privileges gives back to the agent unchanged,
# with SHELLOPTS and BASHOPTS as they came, in place of what this bash exports
# for them. Pen refuses LD_ and glibc's file-naming variables in the user's
# [env] and in recipes, since the loader applies them to this bash before it
# runs; the unsetting still keeps them from root's programs when the
# container's env gets them some other way, such as a project Dockerfile's
# ENV. TZ, TMPDIR, PATH, BASH_ENV, ENV, SHELLOPTS and BASHOPTS may come from
# [env].
keep_env_from_root() {
  local name
  agent_env=()
  for name in PATH BASH_ENV ENV GCONV_PATH GETCONF_DIR GLIBC_TUNABLES HOSTALIASES LOCALDOMAIN LOCPATH \
    MALLOC_TRACE NIS_PATH NLSPATH RESOLV_HOST_CONF RES_OPTIONS TMPDIR TZ TZDIR "${!LD_@}"; do
    [ -n "${!name+set}" ] || continue
    agent_env+=("$name=${!name}")
    unset -v "$name"
  done
  read_started_options
  [ -z "${started_shellopts+set}" ] || agent_env+=("SHELLOPTS=$started_shellopts")
  [ -z "${started_bashopts+set}" ] || agent_env+=("BASHOPTS=$started_bashopts")
  export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
}

# Run just before the exec of the agent's or an attached command, after the
# drop. bash -p exports its own options for SHELLOPTS and BASHOPTS when they
# were in its env, privileged among them, which would keep a child bash from
# reading BASH_ENV. So this turns privileged off and sets each option they
# named, as a bash without -p sets them when it starts, and the command gets
# what exec "$@" from such a bash would give it: nothing when they weren't
# set. shopt, not set, since its errors don't end a shell in POSIX mode. Each
# value splits on : alone, so a part holding a newline is one invalid name, as
# it is at a start; a name bash doesn't know is skipped, as it is there. A
# start turns extdebug on, fails to load bashdb (not in the image) and turns
# it off again, so BASHOPTS naming it never reaches the command.
use_started_options() {
  local option rest
  if [ -n "${started_shellopts+set}" ]; then
    shopt -uo privileged
    rest=$started_shellopts:
    while [ -n "$rest" ]; do
      option=${rest%%:*} rest=${rest#*:}
      shopt -so "$option" 2>/dev/null || :
    done
  fi
  if [ -n "${started_bashopts+set}" ]; then
    rest=$started_bashopts:
    while [ -n "$rest" ]; do
      option=${rest%%:*} rest=${rest#*:}
      [ "$option" != extdebug ] || continue
      shopt -s "$option" 2>/dev/null || :
    done
  fi
}

# Re-runs this script as the agent user under tini, in phase $1 (agent for a
# session's start, exec for a docker exec mode) with the remaining arguments
# and every capability cleared. The start and every docker exec mode drop
# privileges here, so they all get the same user, groups and capabilities.
# docker exec gets the container's env, not what the start exported, so this
# sets everything the agent's env adds. env, run after the drop, gives back
# what keep_env_from_root kept from root.
drop_privileges() {
  local phase=$1 account
  shift
  export HOME=/home/agent PEN_PHASE="$phase"

  if [ "$PEN_UID" = 0 ]; then
    export USER=agent LOGNAME=agent
    # Claude Code refuses skip-permissions as root unless told it's sandboxed.
    export IS_SANDBOX=1
    # Java takes user.home from passwd, where root's home is /root on the
    # read-only root filesystem, so Maven, Gradle and the rest couldn't write
    # their caches. (The other tools go by $HOME, and passwd can't be changed
    # here.) A JAVA_TOOL_OPTIONS from the user's [env] comes after, so its own
    # -Duser.home wins. Every JVM prints this setting to stderr when it starts.
    export JAVA_TOOL_OPTIONS="-Duser.home=$HOME${JAVA_TOOL_OPTIONS:+ $JAVA_TOOL_OPTIONS}"
    # noroot: UID 0 gets no capabilities from execve; locked, so it can't be
    # undone. With the bounding set empty and no-new-privileges, the agent
    # has no capabilities at all, ever. The root filesystem is read-only
    # (compose override), so UID 0 can't change the image's files either.
    exec setpriv --reuid=0 --regid=0 --clear-groups \
      --securebits=+noroot,+noroot_locked,+no_setuid_fixup,+no_setuid_fixup_locked,+keep_caps_locked \
      --bounding-set=-all --inh-caps=-all \
      /usr/bin/env "${agent_env[@]}" /usr/bin/tini -s -g -- "$0" "$@"
  fi

  # agent, or the .NET SDK image's app account when the start reused it.
  account=$(getent passwd "$PEN_UID") || die "no user has UID $PEN_UID"
  export USER="${account%%:*}" LOGNAME="${account%%:*}"
  # Drop to agent with an empty bounding set and no inheritable caps.
  # no-new-privileges (compose) stops it getting any back. At the start, tini
  # becomes PID 1 as agent, so no root process is left in the container.
  exec setpriv --reuid="$PEN_UID" --regid="$PEN_GID" --init-groups \
    --bounding-set=-all --inh-caps=-all \
    /usr/bin/env "${agent_env[@]}" /usr/bin/tini -s -g -- "$0" "$@"
}

# The start's root phase. Never returns.
start_as_root() {
  if [ "$PEN_UID" != 0 ]; then
    # Reuse an existing group with this GID (on the Mac, GID 20 is Ubuntu's
    # `dialout`); otherwise create `agent`.
    if ! getent group "$PEN_GID" >/dev/null; then
      groupadd -K GID_MIN=1 -g "$PEN_GID" agent
    fi
    if existing=$(getent passwd "$PEN_UID"); then
      # The .NET recipe supplies the SDK image's app (1654). Reuse that account
      # when it matches the host, with Pen's home, shell and primary group, so
      # passwd-based home lookups still find the sandbox home. Other UID/name
      # combinations remain errors.
      if [ "$PEN_UID" = 1654 ] && [ "${existing%%:*}" = app ]; then
        usermod -d /home/agent -s /bin/bash -g "$PEN_GID" app
      else
        die "UID $PEN_UID is already taken in the image by '${existing%%:*}'"
      fi
    else
      # -M: the home dir is a mount, don't create it. UID_MIN=1: the Mac's 501
      # is below Ubuntu's default range.
      useradd -M -K UID_MIN=1 -u "$PEN_UID" -g "$PEN_GID" -d /home/agent -s /bin/bash agent
    fi

    # The sandbox home and the NuGet cache every sandbox shares are host dirs
    # the CLI creates, so they're already the host user's (or, with rootless
    # Docker, container root's, which maps to the host user). This chown is a
    # fallback: when a host dir is gone by the time Docker mounts it (deleted
    # after the CLI created it, say), Docker creates it root-owned. Not
    # recursive: a new one is empty, and an existing one is already ours.
    for dir in /home/agent "${NUGET_PACKAGES:-}"; do
      [ -n "$dir" ] && [ -d "$dir" ] || continue
      if [ "$(stat -c %u:%g "$dir")" != "$PEN_UID:$PEN_GID" ]; then
        chown "$PEN_UID:$PEN_GID" "$dir"
      fi
    done
  fi

  # Created before the chown, while root still owns it, since root can't
  # change the mode of a file it doesn't own here.
  mkdir -p -m 0755 "$attach_dir"
  mkdir -p -m 0711 "$state_dir"
  chown "$PEN_UID:$PEN_GID" "$state_dir"

  drop_privileges agent "$@"
}

# How long the agent phase waits for the session's proxy: for its git filter's
# mount, then for it to accept a connection, both within this.
proxy_wait=60

# Waits until the deadline $1 (in SECONDS) for the session's proxy (proxy:3128)
# to accept a connection, ending the session if it doesn't. Pen starts the
# proxy once this container runs, so it may not be there yet, and until then
# the name doesn't resolve. A connection that sends nothing leaves nothing in
# the proxy's event log.
wait_for_proxy() {
  local probe deadline=$1
  until { exec {probe}<>/dev/tcp/proxy/3128; } 2>/dev/null; do
    [ "$SECONDS" -lt "$deadline" ] \
      || die "the session's proxy didn't start within $proxy_wait seconds, so the session can't reach the network: ending it"
    sleep 0.1
  done
  exec {probe}>&-
}

# Escapes path $1 as /proc/self/mountinfo shows a mount point (space, tab,
# newline and backslash as \ooo), into escaped_path.
escape_mount_point() {
  escaped_path=${1//\\/\\134}
  escaped_path=${escaped_path// /\\040}
  escaped_path=${escaped_path//$'\t'/\\011}
  escaped_path=${escaped_path//$'\n'/\\012}
}

# Succeeds if the git filter (type fuse.pen-git-filter) is mounted at the path
# escaped_path names, in this container's mount namespace.
has_git_filter() {
  local point rest
  while read -r _ _ _ _ point rest; do
    [ "$point" = "$escaped_path" ] && [[ " $rest " == *" - fuse.pen-git-filter "* ]] && return 0
  done </proc/self/mountinfo
  return 1
}

# Succeeds if a mount's root is at the path escaped_path names, in this
# container's mount namespace, and with $1 "ro", the mount on top there (the
# last the mount table lists there) is read-only.
has_protection() {
  local point options top=
  while read -r _ _ _ _ point options _; do
    [ "$point" = "$escaped_path" ] && top=$options
  done </proc/self/mountinfo
  [ -n "$top" ] || return 1
  [ "$1" != ro ] || [[ "$top" == ro || "$top" == ro,* ]]
}

# Where PEN_PROTECT names the paths the session's proxy protects (a line each:
# "self-bind:" and a directory it binds over itself, or "protect:" and a file
# or directory it makes read-only, as pen-proxy check names them to start.sh,
# whose "read-only:" is a read-only git filter export's), waits until the
# deadline $1 (in SECONDS) for each to be a mount's root here, read-only where
# it's to be, ending the session if one isn't. No other mount is made at those
# paths, so until the proxy has made them, a protected path is still writable:
# the agent never runs before. The proxy makes them before it mounts its git
# filter, so this comes first.
wait_for_protection() {
  local deadline=$1 line path mode
  [ -n "${PEN_PROTECT:-}" ] || return 0
  while IFS= read -r line; do
    case $line in
      self-bind:/*) path=${line#self-bind:} mode=rw ;;
      protect:/*) path=${line#protect:} mode=ro ;;
      '') continue ;;
      *) die "PEN_PROTECT has a line it can't read: ending the session" ;;
    esac
    escape_mount_point "$path"
    until has_protection "$mode"; do
      [ "$SECONDS" -lt "$deadline" ] \
        || die "the session's proxy didn't protect $path within $proxy_wait seconds: ending it"
      sleep 0.1
    done
  done <<<"$PEN_PROTECT"
}

# Where PEN_GIT_FILTER names the directories the session's proxy serves (the
# git dir and the submodules' checkouts, a line each), waits until the deadline
# $1 (in SECONDS) for its git filter to be mounted at each, ending the session
# if one isn't. Until then the empty read-only tmpfs Pen mounts there first
# shows, where Git finds no repo. The proxy mounts the filter before it starts
# serving, so this comes first.
wait_for_git_filter() {
  local deadline=$1 root
  [ -n "${PEN_GIT_FILTER:-}" ] || return 0
  while IFS= read -r root; do
    [ -n "$root" ] || continue
    escape_mount_point "$root"
    until has_git_filter; do
      [ "$SECONDS" -lt "$deadline" ] \
        || die "the session's proxy didn't mount its git filter at $root within $proxy_wait seconds, so git can't be used there: ending it"
      sleep 0.1
    done
  done <<<"$PEN_GIT_FILTER"
}

# Waits up to ready_wait seconds for the agent phase to write ready, which
# proves the user exists and the seed was synced. The agent phase writes it
# only after its wait for the proxy, so this always waits longer than that,
# with 30 seconds more for setting up the user and syncing the seed.
ready_wait=$((proxy_wait + 30))
wait_until_ready() {
  local deadline=$((SECONDS + ready_wait))
  until [ -e "$state_dir/ready" ]; do
    [ "$SECONDS" -lt "$deadline" ] \
      || die "the session isn't ready: its agent didn't start within $ready_wait seconds"
    sleep 0.1
  done
}

# Registers attach $1: creates <ID>.pid exclusively, holding this process's
# PID and start time, which tini keeps through exec. A root-only lock
# serializes registrations, so a file found under it that names no running
# process belongs to an attach that has exited and is removed: an ended attach
# leaves its file behind, since it can't remove it once it has dropped
# privileges.
register() {
  local id=$1 registry file mask registration
  registration=$attach_dir/$id.pid
  mask=$(umask)
  umask 077
  # Read-write, which doesn't wait on a FIFO.
  exec {registry}<>"$registry_lock"
  flock -w 10 "$registry" || die "couldn't register the attach: another one held $registry_lock for 10 seconds"
  for file in "$attach_dir"/*.pid; do
    # An empty attach/ leaves the pattern as it is.
    [ -e "$file" ] || [ -L "$file" ] || continue
    is_running "$file" || rm -f "$file"
  done
  # What's left after the sweep names a running attach.
  if [ -e "$registration" ] || [ -L "$registration" ]; then
    die "attach $id is already running"
  fi
  read_stat "$$" || die "couldn't read this process's start time"
  # Readable, so the agent's end wait and --signal can read it. Created
  # exclusively (dd's excl), so it never opens what's already there. Written
  # in one write, before ending is checked, so the end wait reads it whole or
  # the attach sees ending. dd creates the file before it writes, so a failed
  # write (a full /run/pen) leaves it behind; rm unlinks the name without
  # opening or following it.
  umask 022
  if ! printf '%s %s\n' "$$" "$proc_start" | dd of="$registration" conv=excl status=none 2>/dev/null; then
    rm -f "$registration"
    die "couldn't register attach $id: writing $registration failed"
  fi
  exec {registry}>&-
  umask "$mask"
}

# --attach, as root. Never returns.
attach_as_root() {
  local id=${1:-}
  is_id "$id" && [ "${2:-}" = -- ] || die "$usage"
  shift 2
  [ "$#" -gt 0 ] || set -- bash -l
  wait_until_ready
  register "$id"
  # After registering: the end wait writes ending before it counts
  # registrations, so an attach is either counted or refused here.
  if [ -e "$state_dir/ending" ]; then
    rm -f "$attach_dir/$id.pid"
    die "the session is ending"
  fi
  drop_privileges exec --attached -- "$@"
}

# Sets attached to the number of registrations naming a running process.
count_attached() {
  local file
  attached=0
  for file in "$attach_dir"/*.pid; do
    # An empty attach/ leaves the pattern as it is.
    [ -e "$file" ] || continue
    if is_running "$file"; then
      attached=$((attached + 1))
    fi
  done
}

# After the agent exits: marks the session ending, then waits while attached
# processes run. INT (Ctrl-C on the session's terminal) or a second stop (see
# hang_up) ends the wait.
end_wait() {
  interrupted=0
  trap 'interrupted=1' INT
  # Read-write, which doesn't wait on a FIFO the agent put there.
  : 1<>"$state_dir/ending" || :
  count_attached
  if [ "$attached" = 0 ] || [ "$interrupted" = 1 ] || [ "$stops" -ge 2 ]; then
    return 0
  fi
  if [ "$attached" = 1 ]; then
    echo "pen-entrypoint: 1 attached shell is still running; waiting for it to exit (Ctrl-C ends the session now)" >&"$stderr" || :
  else
    echo "pen-entrypoint: $attached attached shells are still running; waiting for them to exit (Ctrl-C ends the session now)" >&"$stderr" || :
  fi
  while [ "$interrupted" = 0 ] && [ "$stops" -lt 2 ]; do
    sleep 0.5 || :
    count_attached
    [ "$attached" -gt 0 ] || return 0
  done
}

# Passes signal $1, which tini sent to this script's process group, on to the
# agent if it has left the group (setsid or setpgid), as tini passed every
# signal to the agent's group when the agent was its child. An agent still in
# the group got it already, as did the agent's group when the terminal sent it
# there. Only to the agent's own group or the agent itself, never to a group
# it chose: -1 would be every process.
forward() {
  [ -n "$agent" ] && read_stat "$agent" && [ "$proc_group" != "$own_group" ] || return 0
  if [ "$proc_group" = "$agent" ]; then
    kill -s "$1" -- "-$agent" 2>/dev/null || :
  else
    kill -s "$1" "$agent" 2>/dev/null || :
  fi
}

# Runs the agent, "$@", and sets status to its exit status: a normal exit
# passes through, and death by a signal gives 128+n, as tini reported when the
# agent was its child. It runs in the background so that the traps run (and
# pass signals on) while it runs, since bash runs them only once a foreground
# command ends; this changes nothing else. Without job control, bash leaves a
# background command in the script's process group, the terminal's foreground
# one (so it can read the terminal and gets Ctrl-C), but gives it /dev/null as
# stdin and ignores INT and QUIT in it: stdin is passed on explicitly and INT
# and QUIT are reset to their defaults. bash's exec lowers SHLVL by one, but
# not below 0, except in a subshell, so the subshell lowers it itself; setting
# it also rebuilds the env bash execs with, which drops the _ (the last
# command's path) a subshell would otherwise pass on. The agent's env is what
# exec "$@" from this script would give it.
#
# The agent shares this script's process group, so TERM or HUP that the
# agent's own processes send to the group (kill 0) counts as a stop here too
# (see hang_up) and can end the end wait. They gain nothing by it: as the
# same user, they can end the attached processes themselves.
#
# Every trap sets trapped, so a wait cut short by one is told from the
# agent's exit and waited for again. A trap can also run just as wait returns
# the agent's status (TERM to the group reaches both at once), and bash then
# reports that exit no more: once the agent has exited, a further wait gives
# its status, or 127 when the last one already gave it.
run_agent() {
  local agent_start="" last
  ( trap - INT QUIT; SHLVL=$((SHLVL > 0 ? SHLVL - 1 : 0)); use_started_options; exec -- "$@" ) \
    <&0 2>&"$stderr" {stderr}>&- &
  agent=$!
  if read_stat "$agent"; then
    agent_start=$proc_start
  fi
  while :; do
    trapped=0 status=0
    wait "$agent" || status=$?
    [ "$trapped" = 1 ] || break
    if ! read_stat "$agent" || [ "$proc_start" != "$agent_start" ] || [ "$proc_state" = Z ]; then
      last=$status status=0
      wait "$agent" || status=$?
      [ "$status" != 127 ] || status=$last
      break
    fi
  done
  agent=""
}

# Counts a HUP as a stop, unless it and an earlier one are the owner's one
# stop. Pen stops the agent of a session with attached processes through
# --stop-agent, whose HUP comes after stop_marker exists. Closing the owner's
# terminal also hangs up the container's own terminal, and tini passes that
# HUP on here too: before the owner's, after it, or between the marker and
# it. So while the marker exists, the first HUP after a counted one doesn't
# count. Whichever of the two runs this second, the marker exists by then,
# since the owner's HUP comes after it; and the first counts whether or not
# it did. Only one HUP is merged, so a HUP after that pair, or a TERM, is a
# second stop. A HUP that isn't the terminal's can be the one merged with
# the owner's (a second --stop-agent, say): the owner's second stop removes
# the container instead. A merged HUP is still passed on, as every HUP is.
# The marker check only looks at the path (stat), so it never blocks.
hang_up() {
  if [ "$merged" = 0 ] && [ "$hangups" -gt 0 ] && [ -e "$stop_marker" ]; then
    merged=1
  else
    stops=$((stops + 1)) hangups=$((hangups + 1))
  fi
}

# The start's agent phase. Never returns.
agent_phase() {
  # A session's start runs this as PID 1's child, so an attached process that
  # runs the entrypoint again is refused here. This doesn't stop the agent: a
  # process it orphans is PID 1's child too. The agent gains nothing by it:
  # it can write ending itself, and it could run its own command anyway.
  [ "$PPID" = 1 ] || die "$usage"
  # Seed policy and Docker runtime settings have separate ownership.
  /usr/local/lib/pen/sync-seed.sh /etc/pen/seed "$HOME" "$PROJECT_DIR"
  # Before docker-proxy.sh looks the proxy up, and before ready.
  local deadline=$((SECONDS + proxy_wait))
  wait_for_protection "$deadline"
  wait_for_git_filter "$deadline"
  wait_for_proxy "$deadline"
  /usr/local/lib/pen/docker-proxy.sh

  [ "$#" -gt 0 ] || set -- bash -l
  # bash reports a foreground child's death by a signal ("Terminated") on its
  # own stderr, which the agent's exec never did. So the script's stderr is
  # /dev/null from here, and the agent and the end wait's message get the
  # session's.
  exec {stderr}>&2 2>/dev/null
  # The agent runs as a child, so this script can wait for attached processes
  # once it exits. Trapped, not ignored, so the agent gets the default
  # dispositions: Ctrl-C and Ctrl-\ (or tini passing them to the group without
  # a terminal) still reach it, and the script itself survives them. TERM and
  # HUP reach the agent the same way; a second stop ends the end wait, where
  # the owner's --stop-agent and a hangup of the container's terminal count
  # as one (hang_up). So does every other signal tini passes on that would
  # end the script by default, as tini passed every signal to the agent's
  # group when it was its child.
  stops=0 hangups=0 merged=0 interrupted=0 stop_status=0 status=0 trapped=0 agent=""
  own_group=$$
  if read_stat "$$"; then
    own_group=$proc_group
  fi
  local signal
  for signal in INT QUIT USR1 USR2 PIPE ALRM STKFLT XCPU XFSZ VTALRM PROF IO PWR; do
    trap "trapped=1; forward $signal" "$signal"
  done
  for ((signal = $(kill -l RTMIN); signal <= $(kill -l RTMAX); signal++)); do
    trap "trapped=1; forward $signal" "$signal"
  done
  trap 'trapped=1 stop_status=129; hang_up; forward HUP' HUP
  trap 'trapped=1 stops=$((stops + 1)) stop_status=143; forward TERM' TERM
  : 1<>"$state_dir/ready" || :
  if [ "$stops" = 0 ]; then
    run_agent "$@"
  else
    status=$stop_status
  fi
  end_wait
  exit "$status"
}

# --attached, after the drop: runs CMD as tini's child. The registration names
# tini, so background jobs CMD leaves behind don't hold the session up. Never
# returns.
run_attached() {
  [ "${1:-}" = -- ] || die "$usage"
  shift
  export PEN_PHASE=agent
  use_started_options
  exec -- "$@"
}

# --signal, after the drop: to attach ID's tini, only while it runs. Exits 3
# when ID has no registration, as while its --attach waits for ready or the
# registry's lock, or one it hasn't finished: register has created the file
# but not yet written it, or the process it names hasn't dropped privileges
# yet, so the agent's user can't signal it. pen attach tries again on 3, for a
# while. An attach that has ended gives 1 while its file is left, and 3 once
# another attach's registration has swept it.
signal_attached() {
  local id=$1 signal=$2 registration
  # Apart: local's words are all expanded before it sets id.
  registration=$attach_dir/$id.pid
  if ! is_running "$registration"; then
    if { [ ! -e "$registration" ] && [ ! -L "$registration" ]; } || is_unwritten "$registration"; then
      echo "pen-entrypoint: attach $id isn't registered" >&2
      exit 3
    fi
    # register may have written its line between the two reads, so look once more.
    is_running "$registration" || die "attach $id isn't running"
  fi
  # Under rootless Docker the agent's user is UID 0 too, and can signal it.
  if [ "$EUID" != 0 ] && read_uid "$registered_pid" && [ "$proc_uid" = 0 ]; then
    echo "pen-entrypoint: attach $id hasn't started its command" >&2
    exit 3
  fi
  kill -s "$signal" "$registered_pid"
}

# Succeeds if registration file $1 is a regular file without a whole line:
# register creates it before it writes its one line, so it can be read empty.
# An attach killed between the two leaves it so until the next registration's
# sweep; pen attach's tries end with their window anyway. Reads it as
# is_running does.
is_unwritten() {
  local text
  [ -f "$1" ] && [ ! -L "$1" ] || return 1
  # The dot keeps a trailing newline from the command substitution.
  text=$(dd if="$1" iflag=nonblock,nofollow bs=64 count=1 status=none 2>/dev/null && echo .) || return 1
  [[ $text != *$'\n'. ]]
}

# Reads process $1's real UID into proc_uid. Fails if there's no such process.
read_uid() {
  local key value
  proc_uid=""
  { while read -r key value _; do
    if [ "$key" = Uid: ]; then
      proc_uid=$value
      break
    fi
  done <"/proc/$1/status"; } 2>/dev/null || return 1
  [ -n "$proc_uid" ]
}

# --stop-agent, after the drop. tini put its child, the agent phase, in a
# process group of its own, and the agent phase passes HUP on to an agent that
# has left it. HUP, not TERM: an interactive bash or zsh (the default agent on
# a terminal) ignores TERM, while HUP ends bash, zsh and fish, and by default
# anything that doesn't handle it. The agent phase counts it and the hangup
# that closing the owner's terminal causes as one stop (hang_up), so the end
# wait still runs. The agent phase is PID 1's oldest child (by start time,
# then PID): an orphan tini adopts descends from it, so started no earlier
# and has a higher PID. docker exec processes have no parent in the
# container, so they're never PID 1's children. Found through /proc/*/stat,
# which every kernel has, unlike /proc/1/task/1/children.
stop_agent() {
  local file pid agent="" agent_start=""
  for file in /proc/[0-9]*/stat; do
    pid=${file#/proc/} pid=${pid%/stat}
    read_stat "$pid" && [ "$proc_parent" = 1 ] || continue
    if [ -z "$agent" ] || [ "$proc_start" -lt "$agent_start" ] \
      || { [ "$proc_start" = "$agent_start" ] && [ "$pid" -lt "$agent" ]; }; then
      agent=$pid agent_start=$proc_start
    fi
  done
  [ -n "$agent" ] || die "the agent isn't running"
  kill -s HUP -- "-$agent"
}

# Refuses to go on with any capability: what runs after the drop never runs
# before it, whatever PEN_PHASE says.
require_dropped() {
  local key value
  while read -r key value; do
    case $key in
      CapPrm: | CapEff: | CapBnd:)
        [ "$value" = 0000000000000000 ] || die "refusing to run as the agent with capabilities ($key $value)"
        ;;
    esac
  done </proc/self/status
}

# EUID is bash's own, never taken from the env, and id would be looked up on
# a PATH root doesn't use.
if [ "$EUID" = 0 ] && [ "${PEN_PHASE:-}" != agent ] && [ "${PEN_PHASE:-}" != exec ]; then
  keep_env_from_root
  [ -n "${PEN_UID:-}" ] && [ -n "${PEN_GID:-}" ] || die "PEN_UID and PEN_GID must be set"
  [[ "$PEN_UID" =~ ^[0-9]+$ && "$PEN_GID" =~ ^[0-9]+$ ]] || die "PEN_UID/PEN_GID must be numeric"

  if [ "$PEN_UID" = 0 ]; then
    # Rootless Docker only: UID 0 here must be an unprivileged host user
    # through a user namespace. Without one (identity map), it's real root.
    read -r inside outside count </proc/self/uid_map
    [ "$inside $outside $count" != "0 0 4294967295" ] \
      || die "refusing to run the agent as root (PEN_UID=0) outside rootless Docker"
    [ "$PEN_GID" = 0 ] || die "under rootless Docker PEN_GID must be 0 too"
  fi

  # Only a session's start is PID 1, and all of its arguments are the agent's
  # command. The modes are for docker exec, which never runs PID 1.
  if [ "$$" = 1 ]; then
    start_as_root "$@"
  fi
  # A docker exec process has no parent in the container. UID 0 as PID 1's
  # child is a start under Docker's own init (docker run --init, or a daemon's
  # default-init, which compose.yaml's init: false overrides), or under
  # rootless Docker one of the agent's processes, which has nothing to start.
  [ "$PPID" != 1 ] \
    || die "a session must start as the container's PID 1: start it without Docker's init (init: false)"
  case ${1:-} in
    --attach)
      shift
      attach_as_root "$@"
      ;;
    --signal)
      [ "$#" = 3 ] && is_id "$2" && is_forwarded_signal "$3" || die "$usage"
      drop_privileges exec "$@"
      ;;
    --stop-agent)
      [ "$#" = 1 ] || die "$usage"
      # Before the HUP, which the agent phase then always finds it for.
      # Created exclusively and empty (dd's excl), so it never opens what's
      # already there; one there already (an earlier --stop-agent) does as
      # well.
      dd of="$stop_marker" conv=excl status=none </dev/null 2>/dev/null \
        || [ -e "$stop_marker" ] || [ -L "$stop_marker" ] || die "couldn't create $stop_marker"
      drop_privileges exec "$@"
      ;;
    *)
      die "$usage"
      ;;
  esac
fi

# After the drop, where tini is PID 1. This script is PID 1 without root only
# when the image's USER isn't root, as when a project Dockerfile ends on
# another USER.
[ "$$" != 1 ] || [ "$EUID" = 0 ] \
  || die "the image runs as UID $EUID, not root: a project Dockerfile that sets USER must switch back to USER root at its end"
require_dropped
read_started_options
if [ "${PEN_PHASE:-}" = exec ]; then
  case ${1:-} in
    --attached)
      shift
      run_attached "$@"
      ;;
    --signal)
      [ "$#" = 3 ] && is_id "$2" && is_forwarded_signal "$3" || die "$usage"
      signal_attached "$2" "$3"
      ;;
    --stop-agent)
      stop_agent
      ;;
    *)
      die "$usage"
      ;;
  esac
  exit 0
fi
agent_phase "$@"
