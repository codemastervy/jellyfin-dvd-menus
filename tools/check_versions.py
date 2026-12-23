#!/usr/bin/env python3
"""Weekly check: pinned versions vs. upstream. Prints a Markdown report; lines starting "- **update**" mean an
update is out (the workflow then opens/updates an issue). Only public, unauthenticated release listings are read."""
import json
import os
import re
import urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def get(url):
    req = urllib.request.Request(url, headers={"User-Agent": "dvd-menus-version-check"})
    with urllib.request.urlopen(req, timeout=30) as r:
        return r.read().decode("utf-8", "replace")


def vtuple(v):
    return tuple(int(x) for x in re.findall(r"\d+", v))


def latest_in_listing(url, name, ext):
    found = re.findall(rf"{re.escape(name)}-(\d+(?:\.\d+)+){re.escape(ext)}", get(url))
    return max(found, key=vtuple) if found else None


def latest_folder(url):
    """VideoLAN keeps each release in its own folder (7.1.1/); only the oldest ones are files next to them."""
    found = re.findall(r'href="(\d+(?:\.\d+)+)/"', get(url))
    return max(found, key=vtuple) if found else None


def pinned():
    out = {}
    with open(os.path.join(ROOT, "native", "versions.lock"), encoding="utf-8") as f:
        for line in f:
            if line.strip() and not line.startswith("#"):
                name, version = line.split()[:2]
                out[name] = version
    ci = open(os.path.join(ROOT, ".github", "workflows", "ci.yml"), encoding="utf-8").read()
    out["arm"] = re.search(r"automatic-ripping-machine:(\d+\.\d+\.\d+)@", ci).group(1)
    out["jellyfin"] = re.search(r"jellyfin/jellyfin:(\d+\.\d+)", ci).group(1)
    return out


def main():
    p = pinned()
    rows = []
    checks = [
        ("libdvdnav", lambda: latest_folder("https://download.videolan.org/pub/videolan/libdvdnav/")),
        ("libdvdread", lambda: latest_folder("https://download.videolan.org/pub/videolan/libdvdread/")),
        ("ffmpeg", lambda: latest_in_listing("https://ffmpeg.org/releases/", "ffmpeg", ".tar.xz")),
        ("arm", lambda: json.loads(get("https://api.github.com/repos/automatic-ripping-machine/automatic-ripping-machine/releases/latest"))["tag_name"].lstrip("v")),
        ("jellyfin", lambda: json.loads(get("https://api.github.com/repos/jellyfin/jellyfin/releases/latest"))["tag_name"].lstrip("v")),
    ]
    print("# Upstream versions\n")
    for name, fn in checks:
        have = p.get(name, "?")
        try:
            new = fn()
        except Exception as e:  # noqa: BLE001 - report, don't fail the week
            print(f"- {name}: pinned {have}, could not check ({e})")
            continue
        newer = new and vtuple(new)[:len(vtuple(have))] > vtuple(have) if name == "jellyfin" else new and vtuple(new) > vtuple(have)
        print(f"- {'**update** ' if newer else ''}{name}: pinned {have}, latest {new}")
    print("\nUpdate native/versions.lock (with sha256), the image digests in ci.yml and the Dockerfiles, and let CI "
          "prove fidelity and the ARM hook before merging.")


if __name__ == "__main__":
    main()
