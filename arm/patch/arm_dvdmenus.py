# SPDX-License-Identifier: GPL-2.0-or-later
"""DVD Menus for ARM: back a DVD up whole (dvdbackup -M, decrypted by libdvdcss) into dvd-packager's inbox,
so the disc keeps its menus. Blu-ray, CDs and data discs are not touched. DVD_MENUS=0 = stock ARM.

The backup is written to <inbox>/.partial-<job>/ (the packager ignores dot folders), retried on read errors,
checked (every VOB has the size the IFOs declare, and libdvdnav opens the disc), and only then renamed into
<inbox>/<Title (Year)>-<job>/ in one step. A rip that stays incomplete goes to dvdmenus-failed/ and ARM reports
the failure; it is never handed to the packager."""
import json
import logging
import os
import re
import shutil
import struct
import subprocess
import time

SECTOR = 2048
READ_TIMEOUT = 4 * 3600  # seconds for one attempt; a full dual-layer disc takes under an hour
HOST = os.environ.get("DVDNAV_HOST", "/usr/local/bin/dvdnav-host")


def enabled():
    return os.environ.get("DVD_MENUS", "1").strip() not in ("0", "false", "no", "off", "")


class BackupError(Exception):
    pass


def _u32(b, off):
    return struct.unpack_from(">I", b, off)[0]


def expected_sizes(video_ts):
    """Bytes each VOB set must have, from the IFOs: {"VIDEO_TS.VOB": n, "VTS_01_0.VOB": n, "VTS_01_*": n (title VOBs)}."""
    sizes = {}
    vmg = os.path.join(video_ts, "VIDEO_TS.IFO")
    with open(vmg, "rb") as f:
        b = f.read(0x100)
    if b[:12] != b"DVDVIDEO-VMG":
        raise BackupError("VIDEO_TS.IFO is not a DVD-Video VMG")
    last, ifo_last, menu = _u32(b, 0x0C), _u32(b, 0x1C), _u32(b, 0xC0)
    if menu:
        sizes["VIDEO_TS.VOB"] = (last - ifo_last - menu) * SECTOR
    n_vts = struct.unpack_from(">H", b, 0x3E)[0]
    for n in range(1, n_vts + 1):
        p = os.path.join(video_ts, f"VTS_{n:02d}_0.IFO")
        if not os.path.exists(p):
            raise BackupError(f"VTS_{n:02d}_0.IFO is missing")
        with open(p, "rb") as f:
            b = f.read(0x100)
        if b[:12] != b"DVDVIDEO-VTS":
            raise BackupError(f"VTS_{n:02d}_0.IFO is not a DVD-Video VTS")
        last, ifo_last, menu, title = _u32(b, 0x0C), _u32(b, 0x1C), _u32(b, 0xC0), _u32(b, 0xC4)
        if menu:
            sizes[f"VTS_{n:02d}_0.VOB"] = (title - menu) * SECTOR
        sizes[f"VTS_{n:02d}_*"] = (last - ifo_last - title) * SECTOR
    return sizes


def verify(disc_dir, host=HOST):
    """Raises BackupError unless the backup is complete and libdvdnav can start it."""
    video_ts = os.path.join(disc_dir, "VIDEO_TS")
    if not os.path.isdir(video_ts):
        raise BackupError("no VIDEO_TS folder")
    files = {f.upper(): os.path.getsize(os.path.join(video_ts, f)) for f in os.listdir(video_ts)}
    for name, want in expected_sizes(video_ts).items():
        if name.endswith("_*"):
            prefix = name[:-1]
            have = sum(s for f, s in files.items() if f.startswith(prefix) and f.endswith(".VOB") and not f.endswith("_0.VOB"))
        else:
            have = files.get(name, 0)
        if have != want:
            raise BackupError(f"{name}: {have} bytes, the IFO says {want} (incomplete read)")
    if host and os.path.exists(host):
        try:
            p = subprocess.run([host, "serve", "--dir", disc_dir], input="INIT\nRUN\nQUIT\n", capture_output=True, text=True,
                               errors="replace", timeout=60)
            replies = [json.loads(line) for line in p.stdout.splitlines() if line.startswith("{")]
        except (OSError, subprocess.TimeoutExpired, ValueError) as e:
            raise BackupError(f"libdvdnav could not check the disc: {e}") from e
        if len(replies) < 2 or any(r.get("r", -1) < 0 for r in replies[:2]) or replies[1].get("state", {}).get("phase") == "error":
            raise BackupError("libdvdnav could not start the disc: " + (p.stderr.strip().splitlines() or ["?"])[-1])


def safe_name(s):
    s = re.sub(r'[<>:"/\\|?*\x00-\x1f]', "", s or "").strip(" .")
    return s[:120] or "Unknown Disc"


def backup_disc(device, inbox, name, meta, retries=3, wait=10, run=subprocess.run, host=HOST, log=logging):
    """Back up device into <inbox>/<name>/. Returns the final path. On failure moves what was read to
    <inbox>/../dvdmenus-failed/<name>/ and raises BackupError."""
    os.makedirs(inbox, exist_ok=True)
    final = os.path.join(inbox, name)
    if os.path.exists(final):
        raise BackupError(f"{final} already exists")
    partial = os.path.join(inbox, ".partial-" + name)
    last_error = "?"
    for attempt in range(1, retries + 1):
        shutil.rmtree(partial, ignore_errors=True)
        os.makedirs(partial)
        log.info(f"DVD Menus: dvdbackup -M, attempt {attempt}/{retries}")
        # -r a: abort on a read error instead of filling with blanks: a partly unreadable disc must not pass
        disc = os.path.join(partial, "DISC")
        p = None
        try:
            p = run(["dvdbackup", "-M", "-r", "a", "-i", device, "-o", partial, "-n", "DISC"], capture_output=True, text=True,
                    errors="replace", timeout=READ_TIMEOUT)
        except (OSError, subprocess.TimeoutExpired) as e:
            # a drive that hangs on a bad disc must not hang the job (and ARM's queue) for ever
            last_error = f"dvdbackup did not finish: {e}"
            log.warning(f"DVD Menus: {last_error}")
        if p is None:
            pass
        elif p.returncode != 0:
            last_error = f"dvdbackup exited {p.returncode}: " + ((p.stderr or "").strip().splitlines() or ["?"])[-1]
            log.warning(f"DVD Menus: {last_error}")
        else:
            try:
                verify(disc, host)
                with open(os.path.join(disc, "job.json"), "w", encoding="utf-8") as f:
                    json.dump(meta, f)
                os.rename(disc, final)  # atomic hand-off to the packager
                shutil.rmtree(partial, ignore_errors=True)
                return final
            except (BackupError, OSError, struct.error) as e:
                last_error = str(e)
                log.warning(f"DVD Menus: backup check failed: {e}")
        if attempt < retries:
            time.sleep(wait)
    failed_root = os.path.join(os.path.dirname(os.path.abspath(inbox)), "dvdmenus-failed")
    os.makedirs(failed_root, exist_ok=True)
    dest = os.path.join(failed_root, name)
    shutil.rmtree(dest, ignore_errors=True)
    if os.path.exists(partial):
        os.rename(partial, dest)
    else:
        os.makedirs(dest)
    with open(os.path.join(dest, "arm-dvdmenus-error.txt"), "w", encoding="utf-8") as f:
        f.write(last_error + "\n")
    raise BackupError(f"backup failed after {retries} attempts: {last_error}")


def rip_dvd(job):
    """ARM entry point (called from main.py for DVDs when DVD_MENUS is on)."""
    from arm.models.job import JobState
    from arm.ripper import utils
    from arm.ui import constants, db

    title = utils.fix_job_title(job)
    name = f"{safe_name(title)}-{job.job_id}"
    inbox = os.environ.get("DVD_MENUS_INBOX") or os.path.join(str(job.config.RAW_PATH), "dvdmenus-inbox")
    meta = {"title": job.title, "year": job.year, "imdb": getattr(job, "imdb_id", None), "label": job.label,
            "video_type": job.video_type, "arm_job": job.job_id}
    job.status = JobState.VIDEO_RIPPING.value
    db.session.commit()
    try:
        path = backup_disc(str(job.devpath), inbox, name, meta, retries=int(os.environ.get("DVD_MENUS_RETRIES", "3")))
    except BackupError as e:
        logging.error(f"DVD Menus: {e}")
        job.status = JobState.FAILURE.value
        db.session.commit()
        utils.notify(job, constants.NOTIFY_TITLE, f"{job.title}: the DVD could not be read completely ({e}). "
                                                  "Nothing was sent to the packager. Clean the disc and try again.")
        return
    logging.info(f"DVD Menus: backup ready for dvd-packager at {path}")
    job.status = JobState.SUCCESS.value
    db.session.commit()
    utils.notify(job, constants.NOTIFY_TITLE, f"{job.title}: DVD backed up with its menus; dvd-packager takes it from here.")
