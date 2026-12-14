# Pen's proxy image: pen-proxy (glibc Native AOT) on scratch, with glibc's
# loader and the libraries the programs here link, OpenSSL's libraries for
# .NET's hashing, a static busybox for start.sh, util-linux's setpriv, which
# busybox's setpriv can't replace (it can't change the user or clear the
# bounding set), and pen-mount, the static helper that mounts the git filter in
# the target's mount namespace (pen-mount.c).
#
# The build context is the repo root, filtered by Dockerfile.dockerignore beside
# this file. The image builds for TARGETARCH amd64 or arm64 on either build
# platform with no emulation: the build stage runs on BUILDPLATFORM and, where
# the two differ, cross-compiles pen-proxy and pen-mount for the target, and it
# takes the target's runtime files from Ubuntu's packages by unpacking them. No
# target code runs in the build, and the final stage has no RUN.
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
# The libraries are in /usr/lib/<triple>, one of the directories glibc's loader
# searches by itself (there's no ld.so.cache), and the loader is there too, with
# a symlink to it at the path the programs name as their interpreter. Before
# the final stage, which takes only the build stage's /out and start.sh, the
# image check reads every entry in /out, running none of them. /out holds only
# directories, each 0755, regular files, and the symlink at pen-proxy's
# interpreter path, which must resolve to the loader in the library dir. readelf
# must read every file's headers without an error: each is an ELF file built
# for the target's machine, each library it names (NEEDED) is in the library
# dir, and its interpreter (PT_INTERP), where it names one, is in the image.
# Libraries are ELF files too, so the check is transitive, and it requires
# libssl.so.3, which .NET loads with dlopen. It also checks the files' modes:
# the four programs 0111, the loader 0755 (execve needs to execute it),
# everything else 0644. And it checks that pen-mount, which runs as root in the
# agent's mount namespace, is static-pie (ELF type DYN with no NEEDED or
# PT_INTERP, for ASLR) with full RELRO and a non-executable stack. A missing
# file or a wrong mode fails the build rather than every start.
#
# Bases are pinned by digest (multi-arch indexes) in the FROM lines, where
# Dependabot bumps them. Packages aren't pinned: Ubuntu's index lists only each
# package's latest version in a pocket, so an exact version stops building at
# the next update, and the pinned base's release gets only security and bug
# fixes. The release workflow builds without a cache, so each release takes the
# latest. Nothing runs a package manager at runtime.

FROM busybox:1.38.0-musl@sha256:80e38f9a1b39188b8bdb28879178edb322a4402b081a9aedda1924609decd6f6 AS busybox

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0-resolute-aot@sha256:a0a791b4c4c8256cd3dcb83006c110222cfdd806fbce556604ccf8da02b24bff AS build
ARG TARGETARCH BUILDARCH
SHELL ["/bin/bash", "-euo", "pipefail", "-c"]
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 LC_ALL=C

# The target's GNU triple, which names its library dir and cross toolchain, and
# its .NET architecture.
RUN case $TARGETARCH in \
      amd64) echo 'triple=x86_64-linux-gnu rid=linux-x64' ;; \
      arm64) echo 'triple=aarch64-linux-gnu rid=linux-arm64' ;; \
      *) echo "unsupported TARGETARCH '$TARGETARCH'" >&2; exit 1 ;; \
    esac > /target

# The toolchain, and the target's runtime packages, downloaded but not
# installed. To cross, dpkg gets the target's architecture, the base's sources
# are kept to the build's, and the target's come from the archive that serves
# it; clang links pen-proxy with the cross gcc's runtime files and the target's
# libc and zlib.
RUN . /target; \
    if [ "$TARGETARCH" = "$BUILDARCH" ]; then \
      packages=(gcc libc6-dev); \
    else \
      . /etc/os-release; \
      case $TARGETARCH in \
        amd64) main=http://archive.ubuntu.com/ubuntu/; security=http://security.ubuntu.com/ubuntu/ ;; \
        arm64) main=http://ports.ubuntu.com/ubuntu-ports/; security=$main ;; \
      esac; \
      sed -i "/^Types:/a Architectures: $BUILDARCH" /etc/apt/sources.list.d/ubuntu.sources; \
      printf 'Types: deb\nURIs: %s\nSuites: %s\nComponents: main\nArchitectures: %s\nSigned-By: /usr/share/keyrings/ubuntu-archive-keyring.gpg\n\n' \
        "$main" "$VERSION_CODENAME $VERSION_CODENAME-updates" "$TARGETARCH" \
        "$security" "$VERSION_CODENAME-security" "$TARGETARCH" \
        > /etc/apt/sources.list.d/target.sources; \
      dpkg --add-architecture "$TARGETARCH"; \
      packages=(clang llvm "gcc-${triple//_/-}" "libc6-dev:$TARGETARCH" "zlib1g-dev:$TARGETARCH"); \
    fi; \
    apt-get update -qq; \
    apt-get install -y -qq --no-install-recommends "${packages[@]}" > /dev/null; \
    mkdir /debs; chown _apt: /debs; cd /debs; \
    apt-get download -qq "libc6:$TARGETARCH" "libssl3t64:$TARGETARCH" "libcap-ng0:$TARGETARCH" \
      "util-linux:$TARGETARCH" "zlib1g:$TARGETARCH" "libzstd1:$TARGETARCH"; \
    ls /debs

# pen-mount, static and single-threaded, as setns into a mount namespace needs,
# and position-independent (static-pie) with full RELRO.
COPY proxy/pen-mount.c /src/proxy/pen-mount.c
RUN . /target; \
    cc=gcc; [ "$TARGETARCH" = "$BUILDARCH" ] || cc=$triple-gcc; \
    mkdir /build; \
    "$cc" -static-pie -O2 -s -Wall -Wextra -Werror -Wformat=2 -Wshadow \
      -fstack-protector-strong -Wl,-z,relro,-z,now,-z,noexecstack -o /build/pen-mount /src/proxy/pen-mount.c

# pen-proxy. The repo root's .editorconfig sets the analyzers' rules for it.
COPY .editorconfig /src/.editorconfig
COPY cli/global.json /src/cli/global.json
COPY cli/Pen.Shared/ /src/cli/Pen.Shared/
COPY cli/Pen.Proxy/ /src/cli/Pen.Proxy/
RUN --mount=type=cache,id=pen-proxy-nuget,target=/root/.nuget/packages,sharing=locked \
    . /target; \
    dotnet publish /src/cli/Pen.Proxy/Pen.Proxy.csproj -c Release -r "$rid" -o /build/pen-proxy -v quiet -nologo

# The image's files, from the build, the unpacked packages and busybox's image.
COPY --from=busybox --chmod=0111 /bin/busybox /out/bin/busybox
RUN . /target; \
    lib=/out/usr/lib/$triple; \
    for deb in /debs/*.deb; do dpkg-deb -x "$deb" /debs/root; done; \
    install -d /out/bin /out/usr/local/bin "$lib"; \
    install -m 0111 /debs/root/usr/bin/setpriv /out/bin/setpriv; \
    install -m 0111 /build/pen-mount /out/usr/local/bin/pen-mount; \
    install -m 0111 /build/pen-proxy/pen-proxy /out/usr/local/bin/pen-proxy; \
    interp=$(readelf -l /out/usr/local/bin/pen-proxy | sed -n 's/^.*\[Requesting program interpreter: \(.*\)\]$/\1/p'); \
    [ -n "$interp" ]; \
    loader=${interp##*/}; \
    install -m 0755 "/debs/root/usr/lib/$triple/$loader" "$lib/$loader"; \
    for name in libc.so.6 libm.so.6 libssl.so.3 libcrypto.so.3 libz.so.1 libzstd.so.1 libcap-ng.so.0; do \
      install -m 0644 "/debs/root/usr/lib/$triple/$name" "$lib/$name"; \
    done; \
    install -d "/out${interp%/*}"; \
    ln -sr "$lib/$loader" "/out$interp"; \
    find /out -exec ls -ld {} + | sort -k9

# The image check (see the top of this file). Paths must resolve inside /out,
# so a symlink to the build stage's own files can't stand in for the image's.
# The image takes /out's entries but not /out itself, whose mode isn't checked.
RUN . /target; \
    lib=/out/usr/lib/$triple; \
    case $TARGETARCH in amd64) machine='Advanced Micro Devices X86-64' ;; arm64) machine=AArch64 ;; esac; \
    fail() { echo "$*" >&2; exit 1; }; \
    in_image() { local real; real=$(realpath -e -- "$1") && [[ $real == /out/* ]] && [ -f "$real" ]; }; \
    programs='/out/bin/busybox /out/bin/setpriv /out/usr/local/bin/pen-mount /out/usr/local/bin/pen-proxy'; \
    for required in $programs "$lib/libssl.so.3"; do \
      in_image "$required" || fail "missing $required"; \
    done; \
    read_elf() { local out; out=$(readelf "$@" 2> /tmp/readelf.err) && [ ! -s /tmp/readelf.err ] \
      || fail "readelf $1 can't read ${*: -1}: $(< /tmp/readelf.err)"; printf '%s\n' "$out"; }; \
    proxy_interp=$(read_elf -lW /out/usr/local/bin/pen-proxy \
      | sed -n 's/^.*\[Requesting program interpreter: \(.*\)\]$/\1/p'); \
    [ -n "$proxy_interp" ] || fail "pen-proxy names no interpreter"; \
    loader=$lib/${proxy_interp##*/}; \
    [ -L "/out$proxy_interp" ] && [ "$(realpath -e "/out$proxy_interp")" = "$loader" ] \
      || fail "/out$proxy_interp isn't a symlink to $loader"; \
    others=$(find /out ! -type f ! -type d | sort | tr '\n' ' '); \
    [ "$others" = "/out$proxy_interp " ] \
      || fail "/out may hold only files, directories and the symlink /out$proxy_interp, but has: $others"; \
    for dir in $(find /out -mindepth 1 -type d | sort); do \
      mode=$(stat -c %a "$dir"); \
      [ "$mode" = 755 ] || fail "$dir is mode $mode, not 755"; \
    done; \
    files=$(find /out -type f | sort); \
    for file in $files; do \
      header=$(read_elf -h "$file"); \
      [ "$(sed -n 's/^ *Machine: *//p' <<< "$header")" = "$machine" ] || fail "$file isn't built for $machine"; \
      dynamic=$(read_elf -d "$file"); \
      needed=$(sed -n 's/^.*(NEEDED) *Shared library: \[\(.*\)\]$/\1/p' <<< "$dynamic" | tr '\n' ' '); \
      for name in $needed; do \
        in_image "$lib/$name" || fail "$file needs $name, which isn't in $lib"; \
      done; \
      program_headers=$(read_elf -lW "$file"); \
      interp=$(sed -n 's/^.*\[Requesting program interpreter: \(.*\)\]$/\1/p' <<< "$program_headers"); \
      [ -z "$interp" ] || in_image "/out$interp" || fail "$file's interpreter $interp isn't in the image"; \
      if [[ " $programs " == *" $file "* ]]; then want=111; \
      elif [ "$file" = "$loader" ]; then want=755; \
      else want=644; fi; \
      mode=$(stat -c %a "$file"); \
      [ "$mode" = "$want" ] || fail "$file is mode $mode, not $want"; \
      if [ "$file" = /out/usr/local/bin/pen-mount ]; then \
        grep -q '^ *Type: *DYN ' <<< "$header" || fail "pen-mount isn't position-independent (static-pie)"; \
        [ -z "$needed$interp" ] || fail "pen-mount isn't static"; \
        grep -q '(FLAGS_1) *Flags:.* NOW.* PIE' <<< "$dynamic" || fail "pen-mount lacks BIND_NOW or the PIE flag"; \
        grep -q '^ *GNU_RELRO ' <<< "$program_headers" || fail "pen-mount lacks RELRO"; \
        grep -q '^ *GNU_STACK .* RW  ' <<< "$program_headers" || fail "pen-mount's stack is executable"; \
        hardening='(static-pie, BIND_NOW, RELRO, NX stack)'; \
      else hardening=''; fi; \
      echo "${file#/out}: mode $mode, needs ${needed:-nothing }${interp:+(interpreter $interp)}$hardening"; \
    done; \
    echo "checked $(wc -w <<< "$files") ELF files for $machine"

FROM scratch
COPY --from=build /out/ /
COPY --chmod=0644 proxy/start.sh /start.sh
# No diagnostics IPC socket: the agent shares the proxy's PID namespace.
ENV PATH=/usr/local/bin:/bin \
    DOTNET_EnableDiagnostics=0
ENTRYPOINT ["/bin/busybox", "sh", "/start.sh"]
