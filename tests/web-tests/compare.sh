#!/bin/sh
# SSIM of each browser's screenshot against the ffmpeg reference; fails below the threshold.
set -eu
ref="$1"; shift
min="${SSIM_MIN:-0.95}"
rc=0
for shot in "$@"; do
  v=$(ffmpeg -hide_banner -nostats -i "$shot" -i "$ref" -lavfi "[0]scale=640:480,format=yuv420p[a];[1]format=yuv420p[b];[a][b]ssim" -f null - 2>&1 \
      | sed -n 's/.*All:\([0-9.]*\).*/\1/p' | tail -1)
  ok=$(awk -v v="$v" -v m="$min" 'BEGIN { print (v >= m) ? "PASS" : "FAIL" }')
  echo "$ok SSIM $(basename "$shot") vs reference: $v (min $min)"
  [ "$ok" = PASS ] || rc=1
done
exit $rc
