# SPDX-License-Identifier: GPL-2.0-or-later
"""Unit tests for arm/patch/arm_dvdmenus.py. A real dvdauthor disc is used when DVDMENUS_TESTDISCS is set
(CI always sets it); DVDNAV_HOST (optional) adds the libdvdnav open check."""
import importlib.util
import json
import os
import shutil
import subprocess
import sys
import tempfile
import types
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
spec = importlib.util.spec_from_file_location("arm_dvdmenus", os.path.join(HERE, "..", "patch", "arm_dvdmenus.py"))
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)

DISCS = os.environ.get("DVDMENUS_TESTDISCS")
HOST = os.environ.get("DVDNAV_HOST") or ""
DISC = os.path.join(DISCS, "basic") if DISCS else None


class Quiet:
    def info(self, *a): pass
    def warning(self, *a): pass


def fake_dvdbackup(results):
    """A dvdbackup stand-in: each call takes the next result: 'ok', 'fail' (exit 255) or 'short' (a truncated VOB)."""
    calls = []

    def run(argv, **kw):
        calls.append(argv)
        what = results[min(len(calls), len(results)) - 1]
        out = os.path.join(argv[argv.index("-o") + 1], argv[argv.index("-n") + 1])
        if what == "fail":
            os.makedirs(os.path.join(out, "VIDEO_TS"), exist_ok=True)
            return subprocess.CompletedProcess(argv, 255, "", "libdvdread: Error reading block 1234\n")
        shutil.copytree(os.path.join(DISC, "VIDEO_TS"), os.path.join(out, "VIDEO_TS"))
        if what == "short":
            vob = sorted(f for f in os.listdir(os.path.join(out, "VIDEO_TS")) if f.endswith("_1.VOB"))[0]
            with open(os.path.join(out, "VIDEO_TS", vob), "r+b") as f:
                f.truncate(os.path.getsize(f.name) - 2048 * 10)
        return subprocess.CompletedProcess(argv, 0, "", "")
    run.calls = calls
    return run


@unittest.skipUnless(DISC and os.path.isdir(DISC or ""), "DVDMENUS_TESTDISCS not set")
class WithDisc(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp()
        self.inbox = os.path.join(self.tmp, "raw", "dvdmenus-inbox")

    def tearDown(self):
        shutil.rmtree(self.tmp)

    def test_expected_sizes_match_the_disc(self):
        sizes = m.expected_sizes(os.path.join(DISC, "VIDEO_TS"))
        self.assertIn("VTS_01_*", sizes)
        m.verify(DISC, HOST)

    def test_truncated_vob_is_detected(self):
        d = os.path.join(self.tmp, "d")
        shutil.copytree(DISC, d)
        vob = os.path.join(d, "VIDEO_TS", "VTS_01_1.VOB")
        with open(vob, "r+b") as f:
            f.truncate(os.path.getsize(vob) - 2048)
        with self.assertRaisesRegex(m.BackupError, "incomplete"):
            m.verify(d, HOST)

    def test_missing_menu_vob_is_detected(self):
        d = os.path.join(self.tmp, "d")
        shutil.copytree(DISC, d)
        os.remove(os.path.join(d, "VIDEO_TS", "VTS_01_0.VOB"))
        with self.assertRaises(m.BackupError):
            m.verify(d, HOST)

    def test_read_errors_are_retried_then_handed_over_atomically(self):
        run = fake_dvdbackup(["fail", "short", "ok"])
        final = m.backup_disc("/dev/sr0", self.inbox, "Test (2000)-7", {"title": "Test", "year": "2000"}, wait=0, run=run, host=HOST, log=Quiet())
        self.assertEqual(3, len(run.calls))
        self.assertTrue(all(c[:4] == ["dvdbackup", "-M", "-r", "a"] for c in run.calls))
        self.assertEqual(os.path.join(self.inbox, "Test (2000)-7"), final)
        self.assertEqual(["Test (2000)-7"], os.listdir(self.inbox))  # no partial left
        self.assertEqual("Test", json.load(open(os.path.join(final, "job.json")))["title"])
        m.verify(final, HOST)

    def test_a_disc_that_never_reads_completely_is_not_handed_over(self):
        run = fake_dvdbackup(["short"])
        with self.assertRaisesRegex(m.BackupError, "after 3 attempts"):
            m.backup_disc("/dev/sr0", self.inbox, "Bad-8", {}, wait=0, run=run, host=HOST, log=Quiet())
        self.assertEqual([], [d for d in os.listdir(self.inbox) if not d.startswith(".")])
        failed = os.path.join(self.tmp, "raw", "dvdmenus-failed", "Bad-8")
        self.assertIn("incomplete", open(os.path.join(failed, "arm-dvdmenus-error.txt")).read())

    def test_rip_dvd_reports_success_and_failure_through_arm(self):
        notes, commits = [], []
        job_state = types.SimpleNamespace(VIDEO_RIPPING=types.SimpleNamespace(value="ripping"),
                                          SUCCESS=types.SimpleNamespace(value="success"), FAILURE=types.SimpleNamespace(value="fail"))
        stubs = {
            "arm": types.ModuleType("arm"), "arm.models": types.ModuleType("arm.models"), "arm.ripper": types.ModuleType("arm.ripper"),
            "arm.ui": types.ModuleType("arm.ui"), "arm.models.job": types.ModuleType("arm.models.job"),
        }
        stubs["arm.models.job"].JobState = job_state
        stubs["arm.ripper"].utils = types.SimpleNamespace(fix_job_title=lambda j: f"{j.title} ({j.year})",
                                                          notify=lambda j, t, b: notes.append(b))
        stubs["arm.ui"].constants = types.SimpleNamespace(NOTIFY_TITLE="ARM notification")
        stubs["arm.ui"].db = types.SimpleNamespace(session=types.SimpleNamespace(commit=lambda: commits.append(1)))
        job = types.SimpleNamespace(title="Test", year="2000", job_id=9, label="TEST", video_type="movie", devpath="/dev/sr0",
                                    config=types.SimpleNamespace(RAW_PATH=os.path.join(self.tmp, "raw")), status=None)
        saved = {k: sys.modules.get(k) for k in stubs}
        sys.modules.update(stubs)
        orig = m.backup_disc
        try:
            m.backup_disc = lambda *a, **k: orig(*a, **dict(k, wait=0, run=fake_dvdbackup(["ok"]), host=HOST, log=Quiet()))
            m.rip_dvd(job)
            self.assertEqual("success", job.status)
            self.assertTrue(os.path.isdir(os.path.join(self.inbox, "Test (2000)-9", "VIDEO_TS")))
            job.job_id = 10
            m.backup_disc = lambda *a, **k: orig(*a, **dict(k, wait=0, run=fake_dvdbackup(["fail"]), host=HOST, log=Quiet()))
            m.rip_dvd(job)
            self.assertEqual("fail", job.status)
            self.assertIn("could not be read completely", notes[-1])
        finally:
            m.backup_disc = orig
            for k, v in saved.items():
                if v is None:
                    sys.modules.pop(k, None)
                else:
                    sys.modules[k] = v


class Trouble(unittest.TestCase):
    """dvdbackup or the check itself breaking must end as a failed backup, never as a crashed or endless ARM job."""

    def backup(self, run):
        with tempfile.TemporaryDirectory() as tmp:
            inbox = os.path.join(tmp, "raw", "inbox")
            with self.assertRaises(m.BackupError) as e:
                m.backup_disc("/dev/sr0", inbox, "X-1", {}, retries=2, wait=0, run=run, host="", log=Quiet())
            self.assertEqual([], [d for d in os.listdir(inbox)])
            self.assertTrue(os.path.exists(os.path.join(tmp, "raw", "dvdmenus-failed", "X-1", "arm-dvdmenus-error.txt")))
            return str(e.exception)

    def test_a_drive_that_hangs(self):
        def run(argv, **kw):
            self.assertEqual(m.READ_TIMEOUT, kw["timeout"])
            raise subprocess.TimeoutExpired(argv, kw["timeout"])
        self.assertIn("did not finish", self.backup(run))

    def test_dvdbackup_missing(self):
        def run(argv, **kw):
            raise FileNotFoundError(2, "No such file", "dvdbackup")
        self.assertIn("dvdbackup", self.backup(run))

    def test_an_ifo_cut_short(self):
        def run(argv, **kw):
            d = os.path.join(argv[argv.index("-o") + 1], "DISC", "VIDEO_TS")
            os.makedirs(d)
            with open(os.path.join(d, "VIDEO_TS.IFO"), "wb") as f:
                f.write(b"DVDVIDEO-VMG")
            return subprocess.CompletedProcess(argv, 0, "", "")
        self.assertIn("after 2 attempts", self.backup(run))


class Pure(unittest.TestCase):
    def test_switch(self):
        for v, want in [("1", True), ("0", False), ("off", False), ("true", True)]:
            os.environ["DVD_MENUS"] = v
            self.assertEqual(want, m.enabled())
        del os.environ["DVD_MENUS"]
        self.assertTrue(m.enabled())

    def test_safe_name(self):
        self.assertEqual("AC DC Live (2003)", m.safe_name("AC/DC Live (2003)").replace("ACDC", "AC DC"))
        self.assertEqual("Unknown Disc", m.safe_name("..."))
        self.assertNotIn("/", m.safe_name("../../etc"))


if __name__ == "__main__":
    unittest.main(verbosity=2)
