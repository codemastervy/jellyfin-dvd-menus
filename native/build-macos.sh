#!/bin/sh
# Development only: builds dvdnav-host for macOS (no seccomp there; the sandbox is Linux-only, use --no-sandbox
# or DVDMENUS_HOST_SANDBOX unset in tests). Needs meson, ninja and pkg-config (e.g. pip install meson ninja pkgconf,
# then PKG_CONFIG=pkgconf). Usage: native/build-macos.sh <outdir>
set -eu
OUT=${1:?outdir}
HERE=$(cd "$(dirname "$0")" && pwd)
WORK=$(mktemp -d)
PREFIX="$WORK/prefix"
mkdir -p "$OUT" "$PREFIX"
grep -v '^#' "$HERE/versions.lock" | while read -r name version url sha; do
  case "$name" in libdvd*) ;; *) continue ;; esac
  file="$WORK/$(basename "$url")"
  curl -fsSL --proto '=https' -o "$file" "$url"
  echo "$sha  $file" | shasum -a 256 -c -
  tar -xf "$file" -C "$WORK"
done
DVDREAD="$WORK/libdvdread-$(awk '$1=="libdvdread"{print $2}' "$HERE/versions.lock")"
DVDNAV="$WORK/libdvdnav-$(awk '$1=="libdvdnav"{print $2}' "$HERE/versions.lock")"
for p in "$HERE"/patches/libdvdnav-*.patch; do patch -d "$DVDNAV" -p2 --fuzz=0 --forward < "$p"; done
(cd "$DVDREAD" && meson setup build --prefix="$PREFIX" --libdir=lib --default-library=static -Dlibdvdcss=disabled \
   --buildtype=plain -Dc_args=-D_LARGEFILE64_SOURCE && ninja -C build install)
(cd "$DVDNAV" && PKG_CONFIG_PATH="$PREFIX/lib/pkgconfig" meson setup build --prefix="$PREFIX" --libdir=lib \
   --default-library=static --buildtype=plain -Dc_args=-D_LARGEFILE64_SOURCE && ninja -C build install)
cc -std=c11 -O2 -Wall -Wextra -Werror -D_LARGEFILE64_SOURCE -I"$PREFIX/include" -o "$OUT/dvdnav-host" \
  "$HERE"/dvdnav-host/main.c "$HERE"/dvdnav-host/engine.c "$HERE"/dvdnav-host/zipvfs.c "$HERE"/dvdnav-host/sandbox.c \
  "$PREFIX/lib/libdvdnav.a" "$PREFIX/lib/libdvdread.a" -lpthread
cc -std=c11 -g -O1 -fsanitize=address,undefined -Wall -Wextra -D_LARGEFILE64_SOURCE -I"$PREFIX/include" -o "$WORK/test_zipvfs" \
  "$HERE"/tests/test_zipvfs.c "$HERE"/dvdnav-host/zipvfs.c
"$WORK/test_zipvfs"
rm -rf "$WORK"
echo "built $OUT/dvdnav-host"
