#!/usr/bin/env bash
# Builds the Pen CLI natively for this machine (Native AOT) and installs it to
# ~/.local/bin/pen, with Pen's proxy image (pen-proxy) built locally for it.
#
#   cli/install.sh                 build and install
#   cli/install.sh --out DIR       build only, leaving the binary in DIR
#   cli/install.sh --container     build in a .NET SDK container even on macOS
#                                  (produces a Linux binary; use with --out)
#   cli/install.sh --proxy-image REF
#                                  build no proxy image; the CLI runs REF
#   cli/install.sh --proxy-out DIR build only pen-proxy, leaving it in DIR
#
# macOS: uses the host .NET 11 SDK and Xcode's command-line tools.
# Linux: builds inside a .NET 11 SDK container, so the host needs only Docker.
#   The binary can't need a newer glibc than the build image has. .NET 11's
#   Ubuntu images are 26.04 (glibc 2.43), so the default is Azure Linux 3.0
#   (glibc 2.38); its binary asks for GLIBC_2.34 and runs on Ubuntu 22.04+ and
#   Debian 12+. Check the server with `ldd --version`; PEN_BUILD_IMAGE
#   overrides the build image.
# The proxy image: pen-proxy is a linux-musl Native AOT binary, built for the
#   host's architecture in an Alpine .NET SDK container (PEN_PROXY_BUILD_IMAGE
#   overrides it) on every OS, then built into the image from proxy/. The image
#   is tagged pen-proxy:<version>-<commit>-<image ID> and pen-proxy:dev, and the
#   CLI is built to run the first, which no other build's image can take.
#   Each rebuild leaves the previous build's tag behind (see CONTRIBUTING.md).
set -euo pipefail

REPO=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
BUILD_IMAGE=${PEN_BUILD_IMAGE:-mcr.microsoft.com/dotnet/sdk:11.0-azurelinux3.0-aot}
# Pinned by digest: pen-proxy links this image's musl, so proxy/Dockerfile's
# alpine stage must stay at least as new as its Alpine (3.24).
PROXY_BUILD_IMAGE=${PEN_PROXY_BUILD_IMAGE:-mcr.microsoft.com/dotnet/sdk:11.0-alpine-aot@sha256:a6a89666d050f5d4806aa03edbc677291c7fb92191b5b2a8f3bccdec869ab87a}
DEST=$HOME/.local/bin

out='' container='' proxy_image='' proxy_out=''
while [ $# -gt 0 ]; do
  case $1 in
    --out) out=${2:?--out needs a directory}; shift 2 ;;
    --container) container=1; shift ;;
    --proxy-image) proxy_image=${2:?--proxy-image needs an image reference}; shift 2 ;;
    --proxy-out) proxy_out=${2:?--proxy-out needs a directory}; shift 2 ;;
    -h|--help) sed -n '2,25p' "$0"; exit 0 ;;
    *) echo "install.sh: unknown argument $1" >&2; exit 2 ;;
  esac
done

case $(uname -m) in
  x86_64|amd64) arch=x64 docker_arch=amd64 ;;
  arm64|aarch64) arch=arm64 docker_arch=arm64 ;;
  *) echo "install.sh: unsupported architecture $(uname -m)" >&2; exit 1 ;;
esac
[ "$(uname -s)" = Linux ] && container=1
if [ -n "$proxy_out" ] && [ -n "$out$proxy_image" ]; then
  echo "install.sh: --proxy-out builds only pen-proxy, so it takes no --out or --proxy-image" >&2; exit 2
fi

stage=$(mktemp -d "${TMPDIR:-/tmp}/pen-install.XXXXXX")
trap 'rm -rf "$stage"' EXIT

# The command a build container runs in /src to copy the repo, without Git
# metadata or build output, into the directory that follows it, so no
# root-owned obj/ or bin/ lands in the repo.
copy_repo='tar --exclude="./cli/*/bin" --exclude="./cli/*/obj" --exclude=./.git -cf - . | tar -xf - -C'

# Builds pen-proxy (linux-musl, this machine's architecture) into the directory
# $1, which must exist. Linux Native AOT can't cross-compile from macOS, so it
# always builds in a container.
build_pen_proxy() {
  echo "building pen-proxy (linux-musl-$arch) in $PROXY_BUILD_IMAGE"
  docker run --rm \
    -v "$REPO:/src:ro" -v "$1:/out" -v pen-cli-build-nuget:/root/.nuget/packages \
    -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
    "$PROXY_BUILD_IMAGE" sh -euc "
      mkdir /build && cd /src && $copy_repo /build
      dotnet publish /build/cli/Pen.Proxy/Pen.Proxy.csproj -c Release -r linux-musl-$arch -o /build/out -v quiet -nologo
      cp /build/out/pen-proxy /out/pen-proxy
      chown $(id -u):$(id -g) /out/pen-proxy
    "
}

if [ -n "$proxy_out" ]; then
  mkdir -p "$proxy_out"
  proxy_out=$(cd "$proxy_out" && pwd)
  build_pen_proxy "$proxy_out"
  echo "built $proxy_out/pen-proxy (linux/$docker_arch)"
  exit 0
fi

if [ -n "$proxy_image" ]; then
  # It's passed to MSBuild through a shell, so only a reference's characters.
  case $proxy_image in
    [!A-Za-z0-9]* | *[!A-Za-z0-9._/:@-]*)
      echo "install.sh: --proxy-image needs an image reference, such as ghcr.io/owner/pen-proxy:tag" >&2; exit 2 ;;
  esac
else
  version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$REPO/cli/Pen/Pen.csproj")
  commit=$(git -C "$REPO" rev-parse --short=12 HEAD 2>/dev/null || echo unknown)
  context=$stage/proxy-context
  mkdir -p "$context/bin/$docker_arch"
  build_pen_proxy "$context/bin/$docker_arch"
  cp "$REPO/proxy/Dockerfile" "$REPO/proxy/start.sh" "$REPO/proxy/pen-mount.c" "$context/"
  echo "building the proxy image"
  image_id=$(docker build --quiet --platform "linux/$docker_arch" \
    --label "org.opencontainers.image.version=$version" --label "org.opencontainers.image.revision=$commit" \
    -t pen-proxy:dev "$context")
  image_id=${image_id#sha256:}
  case $image_id in
    *[!0-9a-f]* | '') echo "install.sh: docker build gave no image ID for the proxy image" >&2; exit 1 ;;
  esac
  # The image ID makes the tag the CLI runs unique to this image, even between
  # builds of one commit with uncommitted changes, or outside Git.
  proxy_image=pen-proxy:$version-$commit-$(printf %.12s "$image_id")
  docker tag "$image_id" "$proxy_image"
fi

if [ -n "$container" ]; then
  rid=linux-$arch
  echo "building pen ($rid) in $BUILD_IMAGE"
  # Builds from a copy of the repo, so no root-owned obj/ or bin/ lands in it.
  # The NuGet cache is a named volume, so rebuilds don't re-download.
  docker run --rm \
    -v "$REPO:/src:ro" -v "$stage:/out" -v pen-cli-build-nuget:/root/.nuget/packages \
    -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e DOTNET_NOLOGO=1 \
    "$BUILD_IMAGE" bash -euo pipefail -c "
      mkdir /build && cd /src && $copy_repo /build
      dotnet publish /build/cli/Pen/Pen.csproj -c Release -r $rid -o /build/out -p:StripSymbols=true \
        -p:PenProxyImage=$proxy_image -v quiet -nologo
      cp /build/out/pen /out/pen
      chown $(id -u):$(id -g) /out/pen
    "
else
  rid=osx-$arch
  command -v dotnet >/dev/null || { echo "install.sh: the .NET 11 SDK is needed on macOS" >&2; exit 1; }
  xcode-select -p >/dev/null 2>&1 || { echo "install.sh: run xcode-select --install first" >&2; exit 1; }
  echo "building pen ($rid)"
  DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 \
    dotnet publish "$REPO/cli/Pen/Pen.csproj" -c Release -r "$rid" -o "$stage/publish" \
      -p:PenProxyImage="$proxy_image" -v quiet -nologo
  cp "$stage/publish/pen" "$stage/pen"
fi

if [ -n "$out" ]; then
  mkdir -p "$out"
  install -m 0755 "$stage/pen" "$out/pen"
  echo "built $out/pen, running the proxy image $proxy_image"
  exit 0
fi

mkdir -p "$DEST"
# Install by rename, so a running Pen keeps its (old) binary.
install -m 0755 "$stage/pen" "$DEST/.pen.new"
mv -f "$DEST/.pen.new" "$DEST/pen"
"$DEST/pen" --version
case ":$PATH:" in
  *":$DEST:"*) ;;
  *) echo "note: $DEST isn't on your PATH" ;;
esac
