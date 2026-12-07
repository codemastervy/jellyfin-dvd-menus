#!/bin/sh
# Fidelity: every scenario must give byte-identical output on
#   ref  = stock dvdnav_open on the VIDEO_TS folder (no zip, no skeleton, no sandbox)
#   full = sandboxed host on the zip with every VOB
#   skel = sandboxed host on the zip with title VOBs as NAV-pack skeletons (what the packager ships)
# Usage: compare.sh <dvdnav-host> <discs-dir> <out-dir> [--no-sandbox]
set -u
HOST=$1; DISCS=$2; OUT=$3; EXTRA=${4:-}
HERE=$(cd "$(dirname "$0")" && pwd)
mkdir -p "$OUT"
fail=0; n=0
for dir in "$HERE"/scenarios/*/; do
  disc=$(basename "$dir")
  for cmd in "$dir"*.cmd; do
    name="$disc-$(basename "$cmd" .cmd)"
    n=$((n + 1))
    "$HOST" serve --dir "$DISCS/$disc" < "$cmd" > "$OUT/$name.ref" 2> "$OUT/$name.ref.log"; rr=$?
    "$HOST" serve "$DISCS/$disc.full.dvdmenu" $EXTRA < "$cmd" > "$OUT/$name.full" 2> "$OUT/$name.full.log"; rf=$?
    "$HOST" serve "$DISCS/$disc.skel.dvdmenu" $EXTRA < "$cmd" > "$OUT/$name.skel" 2> "$OUT/$name.skel.log"; rs=$?
    if [ $rr -ne 0 ] || [ $rf -ne 0 ] || [ $rs -ne 0 ]; then
      echo "FAIL $name: exit ref=$rr full=$rf skel=$rs"; tail -3 "$OUT/$name.skel.log"; fail=1; continue
    fi
    if ! cmp -s "$OUT/$name.ref" "$OUT/$name.full"; then
      echo "FAIL $name: full sidecar differs from the folder"; diff "$OUT/$name.ref" "$OUT/$name.full" | head -6 | cut -c1-400; fail=1; continue
    fi
    if ! cmp -s "$OUT/$name.ref" "$OUT/$name.skel"; then
      echo "FAIL $name: skeleton differs from the full disc"; diff "$OUT/$name.ref" "$OUT/$name.skel" | head -6 | cut -c1-400; fail=1; continue
    fi
    if grep -q '"fatal"' "$OUT/$name.ref"; then echo "FAIL $name: fatal"; fail=1; continue; fi
    echo "ok   $name ($(wc -l < "$OUT/$name.ref") states)"
  done
done
echo "$n scenarios"
exit $fail
