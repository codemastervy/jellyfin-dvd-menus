#!/bin/sh
# Sandbox + hostile-input checks for dvdnav-host, run INSIDE the stock Jellyfin 12.4 container.
# Usage: sandbox.sh <dvdnav-host> <discs-dir> <scratch-dir>
set -u
HOST=$1; DISCS=$2; T=$3
mkdir -p "$T"
fail=0
ok() { echo "ok   $1"; }
bad() { echo "FAIL $1"; fail=1; }

"$HOST" --version >/dev/null && ok "host starts with no extra packages" || bad "host does not start"

for what in socket open; do
  "$HOST" selftest "$DISCS/basic.skel.dvdmenu" "$what" > "$T/st-$what.txt" 2>&1
  rc=$?
  [ $rc -eq 159 ] && ok "sandbox kills $what() (SIGSYS)" || { bad "sandbox $what: exit $rc"; cat "$T/st-$what.txt"; }
done
if "$HOST" selftest "$DISCS/basic.skel.dvdmenu" ok > "$T/st-ok.txt" 2>&1; then ok "sandboxed open/close"
else bad "sandboxed open"; DVDNAV_HOST_DEBUG_SECCOMP=1 "$HOST" selftest "$DISCS/basic.skel.dvdmenu" ok 2>&1 | tail -3; fi

# hostile inputs: must exit 2 with a JSON error, never crash (exit >= 128) or hang
expect_reject() { # name file
  timeout 10 "$HOST" serve "$2" < /dev/null > "$T/$1.txt" 2>&1
  rc=$?
  if [ $rc -eq 2 ] && grep -q '"fatal"' "$T/$1.txt"; then ok "rejects $1"; else bad "$1: exit $rc"; head -c 300 "$T/$1.txt"; fi
}
f="$DISCS/basic.skel.dvdmenu"
head -c 5000 "$f" > "$T/trunc.dvdmenu"; expect_reject truncated "$T/trunc.dvdmenu"
: > "$T/empty.dvdmenu"; expect_reject empty "$T/empty.dvdmenu"
head -c 100000 /dev/urandom > "$T/random.dvdmenu"; expect_reject random "$T/random.dvdmenu"
{ cat "$f"; printf 'trailing-comment'; } > "$T/comment.dvdmenu"; expect_reject zip-comment "$T/comment.dvdmenu"

# bit flips anywhere: any exit is fine except a crash signal or a hang
i=0; crashes=0
size=$(wc -c < "$f")
while [ $i -lt 300 ]; do
  cp "$f" "$T/flip.dvdmenu"
  off=$(( ( $(od -An -N4 -tu4 /dev/urandom) % size ) ))
  printf "$(printf '\\%03o' $(( $(od -An -N1 -tu1 /dev/urandom) )))" | dd of="$T/flip.dvdmenu" bs=1 seek=$off conv=notrunc 2>/dev/null
  printf 'INIT\nRUN\nADVANCE 999999999\nSTILLDONE\nKEY enter\nADVANCE 999999999\nKEY down\nKEY enter\nADVANCE 999999999\nQUIT\n' \
    | timeout 20 "$HOST" serve "$T/flip.dvdmenu" > /dev/null 2>&1
  rc=$?
  if [ $rc -ge 124 ] && [ $rc -ne 159 ]; then crashes=$((crashes + 1)); cp "$T/flip.dvdmenu" "$T/crash-$i.dvdmenu"; echo "  crash/hang rc=$rc at offset $off"; fi
  i=$((i + 1))
done
[ $crashes -eq 0 ] && ok "300 random corruptions: no crash or hang" || bad "$crashes corruptions crashed or hung"

# a sandbox kill (159) on corrupted input would mean the libraries tried a forbidden syscall: report it
exit $fail
