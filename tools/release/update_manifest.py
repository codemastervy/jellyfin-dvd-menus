#!/usr/bin/env python3
"""Add a plugin version to the Jellyfin plugin repository manifest (manifest.json on GitHub Pages).

usage: update_manifest.py MANIFEST BUILD_YAML --version V --zip ZIP --url URL
"""
import argparse
import datetime
import hashlib
import json
import os
import re


def read_build_yaml(path):
    """Tiny reader for build.yaml: `key: "value"` and folded `key: >` blocks."""
    data, key, block = {}, None, []
    with open(path, encoding="utf-8") as f:
        for line in f.read().splitlines():
            if key is not None:
                if line.startswith("  ") or not line.strip():
                    block.append(line.strip())
                    continue
                data[key] = " ".join(x for x in block if x).strip()
                key, block = None, []
            m = re.match(r"^([A-Za-z]+):\s*(.*)$", line)
            if not m:
                continue
            k, v = m.groups()
            if v == ">":
                key, block = k, []
            elif v:
                data[k] = v.strip().strip('"')
    if key is not None:
        data[key] = " ".join(x for x in block if x).strip()
    return data


def md5(path):
    h = hashlib.md5()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 16), b""):
            h.update(chunk)
    return h.hexdigest()


def update(manifest, meta, version, checksum, url, now=None):
    now = now or datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    entry = next((p for p in manifest if p.get("guid") == meta["guid"]), None)
    if entry is None:
        entry = {"guid": meta["guid"], "versions": []}
        manifest.append(entry)
    entry.update({
        "name": meta["name"],
        "description": meta.get("description", ""),
        "overview": meta.get("overview", ""),
        "owner": meta.get("owner", ""),
        "category": meta.get("category", "General"),
    })
    versions = [v for v in entry.get("versions", []) if v.get("version") != version]
    versions.insert(0, {
        "version": version,
        "changelog": meta.get("changelog", ""),
        "targetAbi": meta["targetAbi"],
        "sourceUrl": url,
        "checksum": checksum,
        "timestamp": now,
    })
    versions.sort(key=lambda v: [int(x) for x in v["version"].split(".")], reverse=True)
    entry["versions"] = versions
    return manifest


def main():
    p = argparse.ArgumentParser()
    p.add_argument("manifest")
    p.add_argument("build_yaml")
    p.add_argument("--version", required=True)
    p.add_argument("--zip", required=True)
    p.add_argument("--url", required=True)
    a = p.parse_args()
    if not a.url.startswith("https://"):
        raise SystemExit("sourceUrl must be https")
    manifest = []
    if os.path.exists(a.manifest):
        with open(a.manifest, encoding="utf-8") as f:
            manifest = json.load(f)
    update(manifest, read_build_yaml(a.build_yaml), a.version, md5(a.zip), a.url)
    with open(a.manifest, "w", encoding="utf-8") as f:
        json.dump(manifest, f, indent=2)
        f.write("\n")


if __name__ == "__main__":
    main()
