#!/usr/bin/env bash
# CI only: put the File Transformation plugin (needed for the web script) into the integration server's plugins.
# One fixed release, checked against its fingerprint. To update: change TAG, run CI, and copy the fingerprint it
# prints once you trust the new release.
set -euo pipefail
dest="$1"
repo="IAmParadox27/jellyfin-plugin-file-transformation"
TAG="3.0.3.0"
SHA256="c608b2ccf802a2cd5fa48632565488a3f0d3ac52cbb51a9ea0c1b8849f8819e9"
tmp="$(mktemp -d)"
gh release download "$TAG" -R "$repo" --pattern 'Release-12.4*.zip' --dir "$tmp"
zips=("$tmp"/*.zip)
[ "${#zips[@]}" = 1 ] || { echo "expected one file, got: ${zips[*]##*/}" >&2; exit 1; }
got="$(sha256sum "${zips[0]}" | cut -d' ' -f1)"
echo "File Transformation $TAG: ${zips[0]##*/} $got"
[ "$got" = "$SHA256" ] || { echo "The download does not match the fingerprint in this script." >&2; exit 1; }
mkdir -p "$dest/File Transformation_$TAG"
unzip -oq "${zips[0]}" -d "$dest/File Transformation_$TAG"
ls -la "$dest/File Transformation_$TAG"
