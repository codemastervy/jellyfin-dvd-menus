#!/bin/sh
# Builds ffmpeg-dvd: FFmpeg with the dvdvideo demuxer (pinned libdvdread/libdvdnav, statically linked) and libx264.
# CPU only, no network protocols, no autodetected libraries. Runs inside the packager image's build stage.
# Usage: build-ffmpeg-dvd.sh <versions.lock> <prefix>
set -eu
LOCK=${1:?versions.lock}
PREFIX=${2:?prefix}
WORK=$(mktemp -d)
DEPS="$WORK/deps"
mkdir -p "$PREFIX" "$DEPS"
grep -v '^#' "$LOCK" | while read -r name version url sha; do
  [ -n "$name" ] || continue
  file="$WORK/$(basename "$url")"
  curl -fsSL --proto '=https' -o "$file" "$url"
  echo "$sha  $file" | sha256sum -c -
  tar -xf "$file" -C "$WORK"
done
v() { awk -v n="$1" '$1==n{print $2}' "$LOCK"; }
(cd "$WORK/libdvdread-$(v libdvdread)" && meson setup build --prefix="$DEPS" --libdir=lib --default-library=static \
   -Dlibdvdcss=disabled --buildtype=release && ninja -C build install)
(cd "$WORK/libdvdnav-$(v libdvdnav)" && PKG_CONFIG_PATH="$DEPS/lib/pkgconfig" meson setup build --prefix="$DEPS" --libdir=lib \
   --default-library=static --buildtype=release && ninja -C build install)
# link x264 statically too, so the runtime image needs nothing extra
mkdir -p "$DEPS/x264/lib"
cp "$(find /usr/lib -name libx264.a | head -1)" "$DEPS/x264/lib/"
cd "$WORK/ffmpeg-$(v ffmpeg)"
PKG_CONFIG_PATH="$DEPS/lib/pkgconfig" ./configure --prefix="$PREFIX" \
  --enable-gpl --disable-autodetect --disable-network --disable-doc --disable-ffplay --disable-debug \
  --enable-zlib --enable-libdvdnav --enable-libdvdread --enable-libx264 \
  --pkg-config-flags=--static --extra-ldflags="-L$DEPS/x264/lib" \
  || { tail -40 ffbuild/config.log; exit 1; }
make -j"$(nproc)"
make install
"$PREFIX/bin/ffmpeg" -hide_banner -demuxers | grep -q ' dvdvideo ' || { echo "dvdvideo demuxer missing"; exit 1; }
"$PREFIX/bin/ffmpeg" -hide_banner -encoders | grep -q libx264 || { echo "libx264 missing"; exit 1; }
if ldd "$PREFIX/bin/ffmpeg" | grep -E 'x264|dvdnav|dvdread'; then echo "expected static x264/dvd libs"; exit 1; fi
rm -rf "$WORK"
