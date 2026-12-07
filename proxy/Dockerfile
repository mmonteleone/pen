# Pen's proxy image: pen-proxy (linux-musl Native AOT) on scratch, with the
# musl loader, a static busybox for start.sh, and util-linux's setpriv, which
# busybox's setpriv can't replace (it can't change the user or clear the
# bounding set).
#
# The build context holds this file, start.sh and bin/<arch>/pen-proxy for each
# TARGETARCH (amd64, arm64), built natively on that architecture: Linux AOT
# can't cross-compile from macOS, and the x64 compiler crashes under emulation.
# cli/install.sh assembles that context for the host's architecture, and the
# release workflow for both.
#
# Bases are pinned by digest (multi-arch indexes), and packages by version.
# Nothing runs a package manager at runtime: setpriv comes from the alpine stage
# at build time. pen-proxy is built against the musl of cli/install.sh's
# PROXY_BUILD_IMAGE, so ALPINE must stay at least as new as that image's Alpine.

ARG ALPINE=alpine:3.25@sha256:69447917796609cfd4bc55d0e4989e311549510ca3c5ee4eb768e25dce5f78bc
ARG BUSYBOX=busybox:1.38.0-musl@sha256:80e38f9a1b39188b8bdb28879178edb322a4402b081a9aedda1924609decd6f6

FROM ${BUSYBOX} AS busybox

FROM ${ALPINE} AS runtime
# The musl loader (libc.musl-* is a symlink to it, kept as one), and setpriv
# with the libraries it links. This layer comes before pen-proxy, so rebuilding
# pen-proxy reuses it rather than running apk again. Alpine's index keeps only
# each package's latest revision, so these exact pins stop building once one is
# bumped: update them with the ALPINE digest.
RUN apk add --no-cache setpriv=2.42.4-r3 libcap-ng=0.9.6-r0 libeconf=0.8.8-r0 \
 && mkdir -p /out/lib /out/usr/lib /out/bin \
 && cp -a /lib/ld-musl-*.so.1 /lib/libc.musl-*.so.1 /out/lib/ \
 && cp -L /usr/lib/libcap-ng.so.0 /usr/lib/libeconf.so.0 /out/usr/lib/ \
 && cp /bin/setpriv /out/bin/setpriv
ARG TARGETARCH
COPY --chmod=0755 bin/${TARGETARCH}/pen-proxy /out/usr/local/bin/pen-proxy
# Each program's libraries are resolved with only the image's files (chroot),
# so one that's missing fails the build rather than every start.
RUN loader=$(echo /out/lib/ld-musl-*.so.1) \
 && chroot /out "${loader#/out}" --list /bin/setpriv \
 && chroot /out "${loader#/out}" --list /usr/local/bin/pen-proxy

FROM scratch
COPY --from=busybox /bin/busybox /bin/busybox
COPY --from=runtime /out/ /
COPY --chmod=0644 start.sh /start.sh
# No diagnostics IPC socket: the agent shares the proxy's PID namespace.
ENV PATH=/usr/local/bin:/bin \
    DOTNET_EnableDiagnostics=0
ENTRYPOINT ["/bin/busybox", "sh", "/start.sh"]
