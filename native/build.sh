#!/bin/sh
# Builds a static (musl, static-pie) dvdnav-host against the pinned libdvdread/libdvdnav.
# Run inside the pinned Alpine image (see .github/workflows/native.yml). Usage: native/build.sh <outdir>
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
  echo "$sha  $file" | sha256sum -c -
  tar -xf "$file" -C "$WORK"
done

DVDREAD="$WORK/libdvdread-$(awk '$1=="libdvdread"{print $2}' "$HERE/versions.lock")"
DVDNAV="$WORK/libdvdnav-$(awk '$1=="libdvdnav"{print $2}' "$HERE/versions.lock")"

for p in "$HERE"/patches/libdvdnav-*.patch; do
  patch -d "$DVDNAV" -p2 --fuzz=0 --forward < "$p"
done

CFLAGS_HARD="-O2 -fPIE -fstack-protector-strong -D_FORTIFY_SOURCE=2 -D_LARGEFILE64_SOURCE"
(cd "$DVDREAD" && CFLAGS="$CFLAGS_HARD" meson setup build --prefix="$PREFIX" --default-library=static \
   -Dlibdvdcss=disabled --buildtype=plain && ninja -C build install)
(cd "$DVDNAV" && CFLAGS="$CFLAGS_HARD" PKG_CONFIG_PATH="$PREFIX/lib/pkgconfig" meson setup build --prefix="$PREFIX" \
   --default-library=static --buildtype=plain && ninja -C build install)

cc -std=c11 $CFLAGS_HARD -Wall -Wextra -Werror -static-pie -Wl,-z,relro,-z,now \
   -I"$PREFIX/include" -o "$OUT/dvdnav-host" \
   "$HERE"/dvdnav-host/main.c "$HERE"/dvdnav-host/engine.c "$HERE"/dvdnav-host/zipvfs.c "$HERE"/dvdnav-host/sandbox.c \
   "$PREFIX/lib/libdvdnav.a" "$PREFIX/lib/libdvdread.a" -lpthread
cc -std=c11 $CFLAGS_HARD -Wall -Wextra -I"$PREFIX/include" -o "$WORK/test_zipvfs" \
   "$HERE"/tests/test_zipvfs.c "$HERE"/dvdnav-host/zipvfs.c
"$WORK/test_zipvfs"
strip "$OUT/dvdnav-host"
"$OUT/dvdnav-host" --version
sha256sum "$OUT/dvdnav-host" > "$OUT/dvdnav-host.sha256"
rm -rf "$WORK"
