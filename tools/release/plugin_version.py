#!/usr/bin/env python3
"""Plugin version from a release tag: v1.2.3 -> 1.2.3.0."""
import re
import sys


def plugin_version(tag: str) -> str:
    m = re.fullmatch(r"v?(\d+)\.(\d+)\.(\d+)", tag.strip())
    if not m:
        raise ValueError(f"not a release tag: {tag!r} (expected like v1.0.0)")
    return ".".join(m.groups()) + ".0"


if __name__ == "__main__":
    print(plugin_version(sys.argv[1]))
