# Pen's proxy image: pen-proxy (linux-musl Native AOT) on scratch, with the
# musl loader, OpenSSL's libraries for .NET's hashing, a static busybox for
# start.sh, util-linux's setpriv, which busybox's setpriv can't replace (it
# can't change the user or clear the bounding set), and pen-mount, the static
# helper that mounts the git filter in the target's mount namespace
# (pen-mount.c).
#
# The build context holds this file, start.sh, pen-mount.c and
# bin/<arch>/pen-proxy for each TARGETARCH (amd64, arm64), built natively on
# that architecture: Linux AOT can't cross-compile from macOS, and the x64
# compiler crashes under emulation. pen-mount is compiled here, in the target
# platform's Alpine.
# cli/install.sh assembles that context for the host's architecture, and the
# release workflow for both.
#
# The agent shares this container's PID namespace and may share pen-proxy's user
# (rootless Docker, or the agent running as the host user), and under rootless
# Docker root here is the agent's root too. A process of the same user can open
# /proc/<pid>/root (and so the control socket), mem and environ of any process
# here that's dumpable, and a file descriptor it opens stays usable afterwards,
# so pen-proxy's own prctl comes too late to close that. Linux makes a process
# non-dumpable from execve on when it can't read the program it runs, so every
# program run here (busybox for start.sh, setpriv, pen-mount, pen-proxy) is
# mode 0111. That holds only while nothing here can read past a file's mode:
# the container must run with cap_drop: [ALL], adding only what start.sh needs
# (SETUID, SETGID, SETPCAP, and for the git filter's mount SYS_ADMIN and
# SYS_CHROOT), never DAC_OVERRIDE or DAC_READ_SEARCH, which start.sh refuses to
# start with. The kernel's fs.suid_dumpable must be 0 or 2 (at 1 it leaves such
# a process dumpable), which start.sh checks too, and nothing in the shared PID
# namespace may have CAP_SYS_PTRACE in the proxy's user namespace: a process
# with it can open any process's files whatever its dumpability. The loader and
# the libraries stay readable, as the loader needs them to be: one unreadable
# file among the program and its loader is enough for execve, and libraries the
# loader maps afterwards don't change dumpability.
#
# Bases are pinned by digest (multi-arch indexes), and packages by version.
# Nothing runs a package manager at runtime: setpriv and OpenSSL come from the
# alpine stage at build time, and pen-mount from the mount-helper stage. pen-proxy is built
# against the musl of cli/install.sh's PROXY_BUILD_IMAGE, so ALPINE must stay at
# least as new as that image's Alpine.

ARG ALPINE=alpine:3.25@sha256:69447917796609cfd4bc55d0e4989e311549510ca3c5ee4eb768e25dce5f78bc
ARG BUSYBOX=busybox:1.38.0-musl@sha256:80e38f9a1b39188b8bdb28879178edb322a4402b081a9aedda1924609decd6f6

FROM ${BUSYBOX} AS busybox

# pen-mount, static and single-threaded, as setns into a mount namespace needs.
# Like the runtime stage's, these pins stop building once Alpine bumps either
# package: update them with the ALPINE digest.
FROM ${ALPINE} AS mount-helper
RUN apk add --no-cache gcc=15.2.0-r9 musl-dev=1.2.6-r7
COPY pen-mount.c /src/pen-mount.c
RUN gcc -static -O2 -s -Wall -Wextra -Werror -Wformat=2 -Wshadow \
      -fstack-protector-strong -o /pen-mount /src/pen-mount.c

FROM ${ALPINE} AS runtime
# The musl loader (libc.musl-* is a symlink to it, kept as one), setpriv with
# the libraries it links, and OpenSSL's libssl and libcrypto, which .NET loads
# at run time (not linked, so --list below doesn't show them) for pen-proxy's
# SHA-1 and SHA-256: the git filter's snapshots and index checks hash with them.
# Libraries stay readable, as the loader needs; none is a program run here. This
# layer comes before pen-proxy, so rebuilding pen-proxy reuses it rather than
# running apk again. Alpine's index keeps only each package's latest revision,
# so these exact pins stop building once one is bumped: update them with the
# ALPINE digest.
RUN apk add --no-cache setpriv=2.42.4-r3 libcap-ng=0.9.6-r0 libeconf=0.8.8-r0 \
      libcrypto3=3.5.10-r0 libssl3=3.5.10-r0 \
 && mkdir -p /out/lib /out/usr/lib /out/bin \
 && cp -a /lib/ld-musl-*.so.1 /lib/libc.musl-*.so.1 /out/lib/ \
 && cp -L /usr/lib/libcap-ng.so.0 /usr/lib/libeconf.so.0 /out/usr/lib/ \
 && cp -L /usr/lib/libssl.so.3 /usr/lib/libcrypto.so.3 /out/usr/lib/ \
 && install -m 0111 /bin/setpriv /out/bin/setpriv
COPY --from=mount-helper --chmod=0111 /pen-mount /out/usr/local/bin/pen-mount
ARG TARGETARCH
COPY --chmod=0111 bin/${TARGETARCH}/pen-proxy /out/usr/local/bin/pen-proxy
# Each program's libraries, and OpenSSL's, are resolved with only the image's
# files (chroot), so one that's missing fails the build rather than every start.
RUN loader=$(echo /out/lib/ld-musl-*.so.1) \
 && chroot /out "${loader#/out}" --list /bin/setpriv \
 && chroot /out "${loader#/out}" --list /usr/local/bin/pen-proxy \
 && chroot /out "${loader#/out}" --list /usr/lib/libssl.so.3

FROM scratch
COPY --from=busybox --chmod=0111 /bin/busybox /bin/busybox
COPY --from=runtime /out/ /
COPY --chmod=0644 start.sh /start.sh
# No diagnostics IPC socket: the agent shares the proxy's PID namespace.
ENV PATH=/usr/local/bin:/bin \
    DOTNET_EnableDiagnostics=0
ENTRYPOINT ["/bin/busybox", "sh", "/start.sh"]
