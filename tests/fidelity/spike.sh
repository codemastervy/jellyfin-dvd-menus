#!/bin/sh
# Step-0 spike checks, run INSIDE the stock Jellyfin 12.4 container:
#   1. the static dvdnav-host runs with no extra packages,
#   2. traces over the sandboxed zip sidecar == traces over the plain VIDEO_TS (stock dvdnav_open),
#   3. the sandbox kills socket() and open().
# Usage (in container): /t/spike.sh /t/dvdnav-host /t/discs
set -u
HOST=$1
DISCS=$2
OUT=${3:-/tmp/traces}
mkdir -p "$OUT"
fail=0

"$HOST" --version || { echo "FAIL: host does not start"; exit 1; }

# scenario name | disc | key script
while IFS='|' read -r name disc keys; do
  [ -n "$name" ] || continue
  "$HOST" trace --dir "$DISCS/$disc" --keys "$keys" > "$OUT/$name.ref.jsonl" 2> "$OUT/$name.ref.err"
  rc_ref=$?
  "$HOST" trace "$DISCS/$disc.full.dvdmenu" --keys "$keys" > "$OUT/$name.zip.jsonl" 2> "$OUT/$name.zip.err"
  rc_zip=$?
  if [ $rc_ref -ne 0 ] || [ $rc_zip -ne 0 ]; then
    echo "FAIL $name: exit ref=$rc_ref zip=$rc_zip"; cat "$OUT/$name.zip.err"; fail=1
    DVDNAV_HOST_DEBUG_SECCOMP=1 "$HOST" trace "$DISCS/$disc.full.dvdmenu" --keys "$keys" 2>&1 >/dev/null | tail -3
  elif ! cmp -s "$OUT/$name.ref.jsonl" "$OUT/$name.zip.jsonl"; then
    echo "FAIL $name: traces differ"; diff "$OUT/$name.ref.jsonl" "$OUT/$name.zip.jsonl" | head -40; fail=1
  else
    echo "ok   $name ($(wc -l < "$OUT/$name.zip.jsonl") events)"
  fi
done <<'EOF'
idle|basic|
play-main|basic|enter
nav-wrap|basic|down,down,down,down,up,up
scene-ch2|basic|down,enter,down,enter
audio-commentary|basic|down,down,enter,down,enter,enter
extras|basic|up,enter
scene-back|basic|down,enter,up,enter,enter
EOF

for what in socket open; do
  "$HOST" selftest "$DISCS/basic.full.dvdmenu" "$what" > "$OUT/selftest-$what.txt" 2>&1
  rc=$?
  if [ $rc -eq 159 ]; then echo "ok   sandbox kills $what (SIGSYS)"; else echo "FAIL sandbox $what: exit $rc"; cat "$OUT/selftest-$what.txt"; fail=1; fi
done
"$HOST" selftest "$DISCS/basic.full.dvdmenu" ok > "$OUT/selftest-ok.txt" 2>&1 \
  && echo "ok   sandboxed open+close" || { echo "FAIL sandboxed open"; cat "$OUT/selftest-ok.txt";
       DVDNAV_HOST_DEBUG_SECCOMP=1 "$HOST" selftest "$DISCS/basic.full.dvdmenu" ok 2>&1 | tail -3; fail=1; }

# hostile inputs must fail cleanly (exit 2, JSON error), never crash
head -c 5000 "$DISCS/basic.full.dvdmenu" > "$OUT/trunc.dvdmenu"
"$HOST" trace "$OUT/trunc.dvdmenu" > "$OUT/trunc.txt" 2>&1
rc=$?; [ $rc -eq 2 ] && echo "ok   truncated zip rejected" || { echo "FAIL truncated zip: exit $rc"; fail=1; }

exit $fail
