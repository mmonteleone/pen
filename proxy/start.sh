# The proxy container's entrypoint, run by busybox sh as root: checks the
# settings pen passes in the environment, makes the session's protected paths
# read-only and mounts the git filter in the target's mount namespace when it
# has them, drops every privilege to the host user, and execs pen-proxy. Any
# missing or invalid setting stops it before pen-proxy starts.
#
#   PEN_PROXY_USER      the host user, uid:gid (decimal)
#   PEN_PROXY_FEATURES  the features to run, comma-separated (may be empty)
#   PEN_PROXY_TARGET    with anything to mount (protected paths or the git
#                       filter): the PID, in the shared PID namespace, of the
#                       init of the container whose mount namespace gets the
#                       mounts (the agent's or dind's), which pen-proxy watches
#                       with the git filter; without PEN_PROXY_ANCHOR, also the
#                       process the mounts are made through, which this waits
#                       to have no capability the container lacks
#   PEN_PROXY_ANCHOR    git-filter in dind's PID namespace only: uid:gid of the
#                       anchor, a process of that user with no capabilities that
#                       dind's init keeps running in its mount namespace; dind's
#                       init has every capability, so the mounts are made
#                       through the anchor, which this waits for
#
# pen-proxy reads everything else from proxy.json (PEN_PROXY_CONFIG), and so
# does this script, through `pen-proxy check`, for what to mount: each path the
# session protects, a directory to bind over itself after "self-bind:" or a
# file or directory to make read-only after "protect:", which pen-mount
# --protect binds in the target as it is at the same path here; then where to
# mount the git filter: each export's root, which pen-proxy serves at the same
# path here.
# pen-proxy also gets PEN_PROXY_FUSE_FDS, a slot for each export in
# proxy.json's order: the descriptor this script opened /dev/fuse on and
# mounted it with, or "-" where pen-mount found no directory to mount over;
# and PEN_PROXY_ROOT_IDS, a slot for each export in the same order: the
# device, inode and birth time pen-mount found at the export's root here as it
# mounted the filter over it (device:inode:birth), or "-" where it mounted none. A target after
# "pinned:" (a nested clone's .git) is mounted with pen-mount --pinned, only
# over the fail-closed mount the session started with; one after "read-only:",
# which comes before any "pinned:", with pen-mount --read-only, which mounts
# the filter read-only.

set -euf

fail() {
  echo "pen-proxy start: $*" >&2
  exit 64
}

# A decimal ID from 0 to 4294967294 (4294967295 is -1, "no change").
is_id() {
  case $1 in
    '' | *[!0-9]* | 0?*) return 1 ;;
  esac
  [ ${#1} -le 10 ] && [ "$1" -le 4294967294 ]
}

[ "$(/bin/busybox id -u)" = 0 ] || fail "must start as root, to drop privileges"

# The agent shares this container's PID namespace and may share pen-proxy's
# user, or under rootless Docker this script's. What keeps it out of
# /proc/<pid>/root (and so the control socket), mem and environ is that Linux
# makes each process here non-dumpable at execve, since its program is mode
# 0111 and the process can't read it. With CAP_DAC_OVERRIDE (bit 1) or
# CAP_DAC_READ_SEARCH (bit 2) in any set it could, and would stay dumpable until
# pen-proxy's own prctl: long enough for the agent to open those files, which
# stay open after. So the container must run with cap_drop: [ALL] and neither
# of them added; any other setup stops here.
#
# The kernel sets dumpability to fs.suid_dumpable, not to non-dumpable, for such
# a program (at execve, and again when setpriv changes uid). At 1 every process
# would stay dumpable until pen-proxy's prctl, so only 0 or 2 will do.
cap_sets=0
own_caps=
while read -r name value; do
  case $name in
    CapInh: | CapPrm: | CapEff: | CapBnd: | CapAmb:)
      case $value in
        '' | *[!0-9a-f]*) fail "can't read its capabilities from /proc/self/status" ;;
      esac
      [ $((0x${value#"${value%?}"} & 6)) = 0 ] \
        || fail "the container has CAP_DAC_OVERRIDE or CAP_DAC_READ_SEARCH; drop them"
      cap_sets=$((cap_sets + 1))
      [ "$name" != CapPrm: ] || own_caps=$value
      ;;
  esac
done </proc/self/status
# Inheritable, permitted, effective and bounding at least (ambient is newer).
[ "$cap_sets" -ge 4 ] || fail "can't read its capabilities from /proc/self/status"

suid_dumpable=
read -r suid_dumpable </proc/sys/fs/suid_dumpable || :
case $suid_dumpable in
  0 | 2) ;;
  '' | *[!0-9]*) fail "can't read fs.suid_dumpable from /proc/sys/fs/suid_dumpable" ;;
  *) fail "fs.suid_dumpable is $suid_dumpable on the host; it must be 0 or 2" ;;
esac

[ -n "${PEN_PROXY_USER+set}" ] || fail "PEN_PROXY_USER isn't set"
case $PEN_PROXY_USER in
  *:*) uid=${PEN_PROXY_USER%%:*} gid=${PEN_PROXY_USER#*:} ;;
  *) fail "PEN_PROXY_USER must be uid:gid" ;;
esac
is_id "$uid" && is_id "$gid" || fail "PEN_PROXY_USER must be uid:gid, both decimal IDs"

[ -n "${PEN_PROXY_FEATURES+set}" ] || fail "PEN_PROXY_FEATURES isn't set"
git_filter=
old_ifs=$IFS
IFS=,
for feature in $PEN_PROXY_FEATURES; do
  case $feature in
    control | egress | watcher) ;;
    git-filter) git_filter=1 ;;
    *) IFS=$old_ifs; fail "PEN_PROXY_FEATURES names an unknown feature" ;;
  esac
done
IFS=$old_ifs

# Succeeds if $1 is a decimal number.
is_number() {
  case $1 in
    '' | *[!0-9]*) return 1 ;;
  esac
}

# Succeeds if $1 is a device, inode and birth time as pen-mount prints them:
# two decimal numbers, then seconds and nanoseconds with a dot between, or "-",
# with colons between the three.
is_root_id() {
  case $1 in
    *:*:*:*) return 1 ;;
    *:*:-) ;;
    *:*:*.*)
      case $1 in
        *.*.*) return 1 ;;
      esac
      ;;
    *) return 1 ;;
  esac
  set -- "${1%%:*}" "${1#*:}"
  set -- "$1" "${2%%:*}" "${2#*:}"
  is_number "$1" && is_number "$2" || return 1
  [ "$3" = - ] && return 0
  is_number "${3%%.*}" && is_number "${3#*.}"
}

# Succeeds if every capability in the mask $1 is in the mask $2, both as
# /proc/<pid>/status shows them (hex, one length). A digit at a time, so no
# number needs more than a few bits.
caps_within() {
  set -- "$1" "$2"
  while [ -n "$1" ]; do
    [ $((0x${1%"${1#?}"} & ~0x${2%"${2#?}"})) = 0 ] || return 1
    set -- "${1#?}" "${2#?}"
  done
}

# Succeeds once process $1 has no capability this script lacks, or when its
# permitted set can't be read (pen-mount then says why it can't open the
# process's mount namespace).
target_settled() {
  target_caps=
  [ -r "/proc/$1/status" ] || return 0
  while read -r name value; do
    [ "$name" != CapPrm: ] || target_caps=$value
  done <"/proc/$1/status"
  case $target_caps in
    '' | *[!0-9a-f]*) return 0 ;;
  esac
  [ ${#target_caps} = ${#own_caps} ] || return 0
  caps_within "$target_caps" "$own_caps"
}

# The host user with no supplementary groups, no capabilities in any set, root
# given none on exec (for rootless Docker, where the host user is root here),
# and no way to gain privileges again. Split into words where it's used (no
# word holds a space, and globbing is off).
drop="--reuid=$uid --regid=$gid --clear-groups"
drop="$drop --inh-caps=-all --ambient-caps=-all --bounding-set=-all"
drop="$drop --securebits=+noroot,+noroot_locked,+no_setuid_fixup,+no_setuid_fixup_locked,+keep_caps_locked"
drop="$drop --no-new-privs"

# Succeeds when /proc/$1/mountinfo shows one mount at "/", setting root_mount to
# its ID.
read_root_mount() {
  root_mount=
  [ -r "/proc/$1/mountinfo" ] || return 1
  while read -r id _ _ _ point _; do
    [ "$point" = / ] || continue
    [ -z "$root_mount" ] || return 1
    root_mount=$id
  done 2>/dev/null <"/proc/$1/mountinfo" || return 1
  [ -n "$root_mount" ]
}

# Succeeds when process $1 can be the anchor: it runs as PEN_PROXY_ANCHOR's user
# and group alone, has no capabilities and no way to gain any, is a child of
# the init, isn't exiting, and is in the init's mount namespace (its root is
# the same mount as the init's, and mount IDs are never shared between
# namespaces). pen-mount checks that last again once it has entered the
# namespace, as the process could die and its PID go to another meanwhile.
is_anchor() {
  state='' ppid='' uids='' gids='' caps='' nnp=''
  [ -r "/proc/$1/status" ] || return 1
  while read -r name a b c d _; do
    case $name in
      State:) state=$a ;;
      PPid:) ppid=$a ;;
      Uid:) uids="$a $b $c $d" ;;
      Gid:) gids="$a $b $c $d" ;;
      CapPrm:) caps=$a ;;
      NoNewPrivs:) nnp=$a ;;
    esac
  done 2>/dev/null <"/proc/$1/status" || return 1
  [ "$uids" = "$anchor_uid $anchor_uid $anchor_uid $anchor_uid" ] \
    && [ "$gids" = "$anchor_gid $anchor_gid $anchor_gid $anchor_gid" ] \
    && [ "$ppid" = "$PEN_PROXY_TARGET" ] && [ "$nnp" = 1 ] || return 1
  case $state in Z | X | x | '') return 1 ;; esac
  case $caps in '' | *[!0]*) return 1 ;; esac
  read_root_mount "$1" && [ "$root_mount" = "$init_root_mount" ]
}

# Succeeds when an anchor runs, setting anchor to its PID: the lowest that
# passes is_anchor.
find_anchor() {
  anchor=
  read_root_mount "$PEN_PROXY_TARGET" || return 1
  init_root_mount=$root_mount
  set +f
  for dir in /proc/[0-9]*; do
    pid=${dir#/proc/}
    [ "$pid" != "$PEN_PROXY_TARGET" ] || continue
    if is_anchor "$pid" && { [ -z "$anchor" ] || [ "$pid" -lt "$anchor" ]; }; then
      anchor=$pid
    fi
  done
  set -f
  [ -n "$anchor" ]
}

# Before anything is mounted, pen-proxy checks proxy.json, with every privilege
# already dropped, and gives the mount targets on its output, a line each (none
# holds a control character): first each path the session protects, parents
# first, after "self-bind:" or "protect:"; then each export's root, a read-only
# one's after "read-only:" and a pinned one's after "pinned:". When it refuses,
# its output is the log line saying why, passed on here.
# shellcheck disable=SC2086 # $drop is split on purpose
if ! targets=$(/bin/setpriv $drop -- /usr/local/bin/pen-proxy check); then
  printf '%s\n' "$targets"
  exit 1
fi
[ -z "$git_filter" ] || [ -n "$targets" ] || fail "pen-proxy check gave no export to mount"

if [ -n "$targets" ]; then
  [ -n "${PEN_PROXY_TARGET:-}" ] || fail "PEN_PROXY_TARGET isn't set, and the mounts need it"
  case $PEN_PROXY_TARGET in
    '' | *[!0-9]* | 0*) fail "PEN_PROXY_TARGET must be a PID" ;;
  esac
  [ ${#PEN_PROXY_TARGET} -le 10 ] || fail "PEN_PROXY_TARGET must be a PID"
  anchored=
  if [ -n "${PEN_PROXY_ANCHOR:-}" ]; then
    case $PEN_PROXY_ANCHOR in
      *:*) anchor_uid=${PEN_PROXY_ANCHOR%%:*} anchor_gid=${PEN_PROXY_ANCHOR#*:} ;;
      *) fail "PEN_PROXY_ANCHOR must be uid:gid" ;;
    esac
    is_id "$anchor_uid" && is_id "$anchor_gid" && [ "$anchor_uid" != 0 ] \
      || fail "PEN_PROXY_ANCHOR must be uid:gid, both decimal IDs, the user not root"
    anchored=1
  fi

  # pen-mount opens the target's mount namespace as the target's user, which
  # Linux allows only while the target has no capability this script lacks. A
  # session's agent starts as root with capabilities of its own (CHOWN) and
  # drops them all moments after its container starts, which is when pen starts
  # this one: so this waits for that, for up to target_wait seconds.
  #
  # In dind's PID namespace the mounts are made through the anchor instead,
  # which dind's init starts again within a second whenever it ends: this waits
  # for one, for as long.
  target_wait=60
  waited=0
  mount_target=$PEN_PROXY_TARGET
  if [ -n "$anchored" ]; then
    until find_anchor; do
      [ "$waited" -lt $((target_wait * 10)) ] \
        || fail "no process of user $PEN_PROXY_ANCHOR with no capabilities runs in the mount namespace of process $PEN_PROXY_TARGET after $target_wait seconds, so nothing can be mounted there"
      /bin/busybox sleep 0.1
      waited=$((waited + 1))
    done
    mount_target=$anchor
  else
    until target_settled "$PEN_PROXY_TARGET"; do
      [ "$waited" -lt $((target_wait * 10)) ] \
        || fail "process $PEN_PROXY_TARGET still has capabilities this container lacks after $target_wait seconds, so nothing can be mounted in its mount namespace"
      /bin/busybox sleep 0.1
      waited=$((waited + 1))
    done
  fi

  # The protected paths first, parents first: a directory bound over itself
  # carries the mounts inside it along, so the git filter goes over what's
  # inside it only afterwards. pen-mount --protect leaves a path that's already
  # protected as asked (when pen-proxy restarts, this runs again), and makes
  # read-only a bind of its own that a run stopped midway left writable. It
  # says what it did on stdout, which is the container's, and why it fails on
  # stderr. It exits 3, binding nothing, where nothing is at the path here
  # (the host removed it), and 4 where it refuses what's there (a symlink,
  # say): this goes on without that path, which pen-proxy reports as
  # unprotected and looks at until it's something pen-mount protects, then
  # fails so this runs again. Any other failure stops this script. pen-proxy
  # tells for itself which mount protects each path, so a path the host
  # replaced while it was down is found however this went. The entrypoint
  # refuses to run the agent until every path is protected, so at the
  # session's start a path left unprotected ends the session. dind gets none
  # of them.
  protect_path() {
    [ -z "$anchored" ] || { IFS=$old_ifs; fail "pen-proxy check gave a path to protect in dind, which gets none"; }
    case $2 in
      /*) ;;
      *) IFS=$old_ifs; fail "pen-proxy check gave a path to protect that isn't an absolute path" ;;
    esac
    status=0
    /usr/local/bin/pen-mount --protect "$1" "$mount_target" "$2" || status=$?
    case $status in
      0 | 3 | 4) ;;
      *) exit 1 ;;
    esac
  }
  old_ifs=$IFS
  IFS='
'
  for target in $targets; do
    case $target in
      self-bind:*) protect_path self-bind "${target#self-bind:}" ;;
      protect:*) protect_path read-only "${target#protect:}" ;;
      /* | read-only:* | pinned:*)
        [ -n "$git_filter" ] || { IFS=$old_ifs; fail "pen-proxy check gave an export to mount without the git filter"; }
        ;;
      *) IFS=$old_ifs; fail "pen-proxy check gave a mount target it doesn't say what to do with" ;;
    esac
  done
  IFS=$old_ifs
fi

if [ -n "$git_filter" ]; then
  # A missing /dev/fuse would make the opens below create a regular file.
  [ -c /dev/fuse ] || fail "/dev/fuse isn't a character device: the container needs the device /dev/fuse"
  # Each export gets a FUSE connection of its own, on the lowest descriptors
  # from 3 this shell doesn't hold already, in proxy.json's order, leaving
  # alone the one busybox sh reads this script through (10), which it would
  # otherwise move mid-read. pen-mount checks the descriptor is /dev/fuse,
  # clears a dead filter mount a previous run left at the export's root, makes
  # a fresh read-only mount there where the host took the old one away, and
  # mounts the filter on top, in the target's mount namespace, never through a
  # symlink. It says why it fails. It exits 3, mounting nothing, where no
  # directory is at the export's root here (the host removed it): that export
  # is left to the watcher, and pen-proxy fails, so this runs again, once a
  # directory is there again; for a pinned export, it exits 3 too where the
  # directory isn't the one the session started with, which is never mounted
  # over again. Once mounted, it prints the root's device, inode and birth time
  # here. Through the anchor, it also checks the anchor is still in the init's
  # mount namespace once it has entered it.
  mount_export() {
    if [ -n "$anchored" ]; then
      # shellcheck disable=SC2086 # $read_only and $pinned are no word or one, on purpose
      /usr/local/bin/pen-mount $read_only $pinned --namespace-of "$PEN_PROXY_TARGET" "$mount_target" "$1" "$2"
    else
      # shellcheck disable=SC2086 # as above
      /usr/local/bin/pen-mount $read_only $pinned "$mount_target" "$1" "$2"
    fi
  }
  fd=3
  fds=
  ids=
  old_ifs=$IFS
  IFS='
'
  for target in $targets; do
    case $target in
      self-bind:* | protect:*) continue ;;
    esac
    read_only=
    pinned=
    case $target in
      read-only:*) read_only=--read-only target=${target#read-only:} ;;
    esac
    case $target in
      /*) ;;
      pinned:/*) pinned=--pinned target=${target#pinned:} ;;
      *) IFS=$old_ifs; fail "pen-proxy check gave a mount target that isn't an absolute path" ;;
    esac
    while [ -e "/proc/$$/fd/$fd" ]; do fd=$((fd + 1)); done
    eval "exec $fd<>/dev/fuse"
    if id=$(mount_export "$fd" "$target"); then
      is_root_id "$id" || { IFS=$old_ifs; fail "pen-mount gave no device, inode and birth time for $target"; }
      fds=${fds:+$fds,}$fd
      ids=${ids:+$ids,}$id
      fd=$((fd + 1))
    else
      status=$?
      # 142 is pen-mount ended by SIGALRM, its patience with a filter mount that doesn't answer.
      [ "$status" = 142 ] && echo "pen-proxy start: pen-mount timed out waiting on the filter mount at $target" >&2
      [ "$status" = 3 ] || exit 1
      eval "exec $fd>&-"
      fds=${fds:+$fds,}-
      ids=${ids:+$ids,}-
    fi
  done
  IFS=$old_ifs
  export PEN_PROXY_FUSE_FDS="$fds"
  export PEN_PROXY_ROOT_IDS="$ids"
fi

# shellcheck disable=SC2086 # $drop is split on purpose
exec /bin/setpriv $drop -- /usr/local/bin/pen-proxy
