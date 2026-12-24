#!/usr/bin/env python3
"""Tests for the weekly version check (run: python3 -I tools/test_check_versions.py). No network."""
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import check_versions as c  # noqa: E402

# download.videolan.org: old releases are files, every newer one is a folder
VIDEOLAN = '''<a href="../">../</a> <a href="0.9.4/">0.9.4/</a> <a href="6.1.3/">6.1.3/</a> <a href="7.0.1/">7.0.1/</a>
<a href="7.1.1/">7.1.1/</a> <a href="10.0.0/">10.0.0/</a> <a href="last/">last/</a>
<a href="libdvdread-4.9.9.tar.xz">libdvdread-4.9.9.tar.xz</a>'''


class CheckVersions(unittest.TestCase):
    def setUp(self):
        self.get, c.get = c.get, lambda url: VIDEOLAN

    def tearDown(self):
        c.get = self.get

    def test_newest_release_folder(self):
        self.assertEqual("10.0.0", c.latest_folder("x"))

    def test_newest_file(self):
        self.assertEqual("4.9.9", c.latest_in_listing("x", "libdvdread", ".tar.xz"))

    def test_pinned_versions_are_found(self):
        self.assertEqual({"libdvdread", "libdvdnav", "ffmpeg", "arm", "jellyfin"}, set(c.pinned()))


if __name__ == "__main__":
    unittest.main()
