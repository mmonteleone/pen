# The proxy container's entrypoint, run by busybox sh as root: checks the
# settings pen passes in the environment, drops every privilege to the host
# user, and execs pen-proxy. Any missing or invalid setting stops it before
# pen-proxy starts.
#
#   PEN_PROXY_USER      the host user, uid:gid (decimal)
#   PEN_PROXY_FEATURES  the features to run, comma-separated (may be empty)
#   PEN_PROXY_TARGET    git-filter only: the target's PID in the shared PID
#                       namespace
#   PEN_PROXY_MOUNT     git-filter only: the absolute path to mount over in
#                       the target
#
# pen-proxy reads everything else from proxy.json (PEN_PROXY_CONFIG).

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
    egress) ;;
    git-filter) git_filter=1 ;;
    *) IFS=$old_ifs; fail "PEN_PROXY_FEATURES names an unknown feature" ;;
  esac
done
IFS=$old_ifs

if [ -n "$git_filter" ]; then
  [ -n "${PEN_PROXY_TARGET:-}" ] || fail "PEN_PROXY_TARGET isn't set, and git-filter needs it"
  case $PEN_PROXY_TARGET in
    '' | *[!0-9]* | 0*) fail "PEN_PROXY_TARGET must be a PID" ;;
  esac
  case ${PEN_PROXY_MOUNT:-} in
    /*) ;;
    *) fail "PEN_PROXY_MOUNT must be an absolute path, and git-filter needs it" ;;
  esac
  # MOUNT: opening /dev/fuse, clearing a dead mount and mounting the filter in
  # the target's mount namespace go here, with the checks that the container's
  # privileges (rootful or rootless Docker) allow it. This image can't mount
  # yet, so it refuses rather than run without the filter.
  fail "git-filter isn't available in this image"
fi

# The host user with no supplementary groups, no capabilities in any set, root
# given none on exec (for rootless Docker, where the host user is root here),
# and no way to gain privileges again.
exec /bin/setpriv \
  --reuid="$uid" --regid="$gid" --clear-groups \
  --inh-caps=-all --ambient-caps=-all --bounding-set=-all \
  --securebits=+noroot,+noroot_locked,+no_setuid_fixup,+no_setuid_fixup_locked,+keep_caps_locked \
  --no-new-privs \
  -- /usr/local/bin/pen-proxy
