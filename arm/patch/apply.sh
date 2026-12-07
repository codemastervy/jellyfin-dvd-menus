#!/bin/sh
# Applies the DVD Menus hook to ARM at $1 (default /opt/arm). Exact match only (--fuzz=0): if a new ARM base
# changed the lines around the hook, this fails loudly and the image is not built, so nothing gets published
# and servers keep the last good image. Never a half-patched ARM: dry run first, then apply, then check.
set -eu
ARM="${1:-/opt/arm}"
HERE="$(cd "$(dirname "$0")" && pwd)"
if ! patch -d "$ARM" -p1 --fuzz=0 --forward --dry-run < "$HERE/hook.patch" >/tmp/hook-dry.txt 2>&1; then
  cat /tmp/hook-dry.txt >&2
  echo "ARM-DVDMENUS PATCH DOES NOT APPLY to this ARM version ($(cat "$ARM/VERSION" 2>/dev/null || echo unknown))." >&2
  echo "arm/ripper/main.py changed around the hook. Update arm/patch/hook.patch for the new base; nothing was published." >&2
  exit 1
fi
patch -d "$ARM" -p1 --fuzz=0 --forward < "$HERE/hook.patch"
cp "$HERE/arm_dvdmenus.py" "$ARM/arm/ripper/arm_dvdmenus.py"
python3 -c "import ast,sys; ast.parse(open(sys.argv[1]).read())" "$ARM/arm/ripper/main.py"
grep -q 'arm_dvdmenus.rip_dvd(job)' "$ARM/arm/ripper/main.py"
grep -q 'from arm.ripper import arm_dvdmenus' "$ARM/arm/ripper/main.py"
if ls "$ARM"/arm/ripper/*.rej "$ARM"/arm/ripper/*.orig >/dev/null 2>&1; then echo "leftover .rej/.orig files" >&2; exit 1; fi
echo "arm-dvdmenus: hook applied to ARM $(cat "$ARM/VERSION" 2>/dev/null || echo '?')"
