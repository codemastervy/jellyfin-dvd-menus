#!/usr/bin/env bash
# CI only: put the File Transformation plugin (needed for the web script) into the integration server's plugins.
# Uses the 3.0.3 release if it exists, else the latest release; takes its build for Jellyfin 12.4.
set -euo pipefail
dest="$1"
repo="IAmParadox27/jellyfin-plugin-file-transformation"
tag="$(gh release list -R "$repo" --limit 50 --json tagName --jq '.[].tagName' | grep -m1 '3\.0\.3' || true)"
[ -n "$tag" ] || tag="$(gh release view -R "$repo" --json tagName --jq .tagName)"
echo "File Transformation release: $tag"
tmp="$(mktemp -d)"
gh release download "$tag" -R "$repo" --pattern 'Release-12.4*.zip' --dir "$tmp"
mkdir -p "$dest/File Transformation_${tag#v}"
unzip -oq "$(ls "$tmp"/*.zip | head -1)" -d "$dest/File Transformation_${tag#v}"
ls -la "$dest/File Transformation_${tag#v}"
