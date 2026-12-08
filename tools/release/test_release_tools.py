#!/usr/bin/env python3
"""Tests for the release scripts (run: python3 -I tools/release/test_release_tools.py)."""
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from plugin_version import plugin_version  # noqa: E402
from update_manifest import read_build_yaml, update  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


class ReleaseTools(unittest.TestCase):
    def test_plugin_version(self):
        self.assertEqual(plugin_version("v1.0.0"), "1.0.0.0")
        self.assertEqual(plugin_version("2.10.3"), "2.10.3.0")
        with self.assertRaises(ValueError):
            plugin_version("v1.0")

    def test_manifest_adds_and_sorts_versions(self):
        meta = read_build_yaml(os.path.join(ROOT, "build.yaml"))
        self.assertEqual(meta["guid"], "5b8f0d7e-2a41-4c39-9d0e-7c1f3e6a9b24")
        self.assertEqual(meta["targetAbi"], "12.4.0.0")
        m = update([], meta, "1.0.0.0", "aa", "https://x.invalid/a.zip", now="t")
        m = update(m, meta, "1.1.0.0", "bb", "https://x.invalid/b.zip", now="t")
        m = update(m, meta, "1.0.0.0", "cc", "https://x.invalid/c.zip", now="t")
        self.assertEqual(len(m), 1)
        self.assertEqual([v["version"] for v in m[0]["versions"]], ["1.1.0.0", "1.0.0.0"])
        self.assertEqual(m[0]["versions"][1]["checksum"], "cc")
        self.assertEqual(m[0]["name"], "DVD Menus")


if __name__ == "__main__":
    unittest.main()
