#!/usr/bin/env bash
# Runs Pen's proxy image as sessions run it (compose.yaml's proxy service) and
# checks that pen-proxy starts as the given user with no capabilities and
# no_new_privs, and exits 0 when stopped. start.sh refuses Docker's default
# capabilities, which include DAC_OVERRIDE. proxy.json is mounted, as the root
# filesystem is read-only. The image must already be local.
#
#   check-proxy-image.sh IMAGE [PLATFORM]
#
# PLATFORM (linux/amd64 or linux/arm64) picks one image of a multi-platform
# tag; without it Docker runs the host's.
set -euo pipefail

image=${1:?usage: check-proxy-image.sh IMAGE [PLATFORM]}
create=(docker create --pull never)
[ -z "${2:-}" ] || create+=(--platform "$2")

config=$(mktemp -d)
container=
cleanup() {
  [ -z "$container" ] || docker rm -f "$container" > /dev/null
  rm -rf "$config"
}
trap cleanup EXIT

echo '{}' > "$config/proxy.json"
chmod 0755 "$config"
chmod 0644 "$config/proxy.json"
container=$("${create[@]}" -e PEN_PROXY_USER=1234:5678 -e PEN_PROXY_FEATURES= \
  --init=false --cap-drop ALL --cap-add SETUID --cap-add SETGID --cap-add SETPCAP \
  --security-opt no-new-privileges:true --read-only --pids-limit 256 --ulimit core=0 \
  --mount "type=bind,source=$config,target=/etc/pen-proxy,readonly" "$image")
docker start "$container" > /dev/null
# The host logs this once it has started, after it handles SIGTERM, so the
# stop below is never ignored.
started='"Message":"pen-proxy started with features: none"'
logs=
for _ in $(seq 60); do
  logs=$(docker logs "$container" 2>&1)
  grep -qF -- "$started" <<< "$logs" && break
  sleep 1
done
grep -qF -- "$started" <<< "$logs" || {
  echo "::error::pen-proxy didn't log its start within 60 s"
  echo "$logs"
  exit 1
}
status=
for _ in $(seq 30); do
  status=$(docker exec "$container" /bin/busybox cat /proc/1/status 2> /dev/null || true)
  grep -q $'^Name:\tpen-proxy$' <<< "$status" && break
  sleep 1
done
for line in $'Uid:\t1234\t1234\t1234\t1234' $'Gid:\t5678\t5678\t5678\t5678' \
  $'CapEff:\t0000000000000000' $'NoNewPrivs:\t1'; do
  grep -qxF -- "$line" <<< "$status" || {
    echo "::error::the proxy image's PID 1 lacks '$line'"
    echo "$status"
    docker logs "$container"
    exit 1
  }
done
docker stop "$container" > /dev/null
exited=$(docker inspect --format '{{.State.ExitCode}}' "$container")
[ "$exited" = 0 ] || { echo "::error::pen-proxy exited $exited when stopped, expected 0"; exit 1; }
echo "the proxy image's PID 1 is pen-proxy as 1234:5678, with no capabilities and no_new_privs, and exited 0"
