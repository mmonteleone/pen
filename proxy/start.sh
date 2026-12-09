# The proxy container's entrypoint, run by busybox sh as root: checks the
# settings pen passes in the environment, mounts the git filter in the target's
# mount namespace when it runs, drops every privilege to the host user, and
# execs pen-proxy. Any missing or invalid setting stops it before pen-proxy
# starts.
#
#   PEN_PROXY_USER      the host user, uid:gid (decimal)
#   PEN_PROXY_FEATURES  the features to run, comma-separated (may be empty)
#   PEN_PROXY_TARGET    git-filter only: the PID, in the shared PID namespace,
#                       of the process whose mount namespace gets the mount
#                       (the init of the agent's or dind's container)
#   PEN_PROXY_MOUNT     git-filter only: the absolute path to mount over in
#                       the target, the root of an export in proxy.json, which
#                       pen-proxy serves at the same path here
#
# pen-proxy reads everything else from proxy.json (PEN_PROXY_CONFIG). For the
# git filter it also gets PEN_PROXY_FUSE_FD, the descriptor this script opened
# /dev/fuse on and mounted.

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
while read -r name value; do
  case $name in
    CapInh: | CapPrm: | CapEff: | CapBnd: | CapAmb:)
      case $value in
        '' | *[!0-9a-f]*) fail "can't read its capabilities from /proc/self/status" ;;
      esac
      [ $((0x${value#"${value%?}"} & 6)) = 0 ] \
        || fail "the container has CAP_DAC_OVERRIDE or CAP_DAC_READ_SEARCH; drop them"
      cap_sets=$((cap_sets + 1))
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

# The host user with no supplementary groups, no capabilities in any set, root
# given none on exec (for rootless Docker, where the host user is root here),
# and no way to gain privileges again. Split into words where it's used (no
# word holds a space, and globbing is off).
drop="--reuid=$uid --regid=$gid --clear-groups"
drop="$drop --inh-caps=-all --ambient-caps=-all --bounding-set=-all"
drop="$drop --securebits=+noroot,+noroot_locked,+no_setuid_fixup,+no_setuid_fixup_locked,+keep_caps_locked"
drop="$drop --no-new-privs"

if [ -n "$git_filter" ]; then
  [ -n "${PEN_PROXY_TARGET:-}" ] || fail "PEN_PROXY_TARGET isn't set, and git-filter needs it"
  case $PEN_PROXY_TARGET in
    '' | *[!0-9]* | 0*) fail "PEN_PROXY_TARGET must be a PID" ;;
  esac
  [ ${#PEN_PROXY_TARGET} -le 10 ] || fail "PEN_PROXY_TARGET must be a PID"
  case ${PEN_PROXY_MOUNT:-} in
    /*) ;;
    *) fail "PEN_PROXY_MOUNT must be an absolute path, and git-filter needs it" ;;
  esac

  # Before anything is mounted, pen-proxy checks proxy.json and that the mount
  # target is one of its exports, with every privilege already dropped. It
  # logs why it refuses.
  # shellcheck disable=SC2086 # $drop is split on purpose
  /bin/setpriv $drop -- /usr/local/bin/pen-proxy check || exit 1

  # A missing /dev/fuse would make the open below create a regular file.
  [ -c /dev/fuse ] || fail "/dev/fuse isn't a character device: the container needs the device /dev/fuse"
  exec 3<>/dev/fuse
  # pen-mount checks descriptor 3 is /dev/fuse, clears a dead filter mount a
  # previous run left at the mount target, and mounts the filter there, in the
  # target's mount namespace, never through a symlink. It says why it fails.
  /usr/local/bin/pen-mount "$PEN_PROXY_TARGET" 3 "$PEN_PROXY_MOUNT" || exit 1
  export PEN_PROXY_FUSE_FD=3
fi

# shellcheck disable=SC2086 # $drop is split on purpose
exec /bin/setpriv $drop -- /usr/local/bin/pen-proxy
