#!/usr/bin/env python3
"""Generates synthetic DVD-Video test discs with ffmpeg + spumux + dvdauthor.

No commercial data: every frame, tone and button is generated here.
Usage: python3 -I tests/testdiscs/build.py <outdir> [disc ...]
Output per disc: <outdir>/<disc>/VIDEO_TS/..., <outdir>/<disc>.full.dvdmenu (IFOs + every VOB) and
<outdir>/<disc>.skel.dvdmenu (title VOBs as NAV-pack skeletons), both stored uncompressed.
Usage as a library: skeleton_bytes()/pack_skeleton_sidecar() for the fidelity tests.
"""
import os
import struct
import subprocess
import sys
import zlib
import zipfile
from pathlib import Path

W, H = 720, 480  # NTSC

# --------------------------------------------------------------------------- PNG (no Pillow)


def write_png(path, w, h, pixels):
    """pixels: bytearray RGBA, row-major."""
    raw = b"".join(b"\x00" + bytes(pixels[y * w * 4:(y + 1) * w * 4]) for y in range(h))

    def chunk(tag, data):
        c = struct.pack(">I", len(data)) + tag + data
        return c + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")
    Path(path).write_bytes(png)


def button_png(path, rects, rgba, fill):
    px = bytearray(W * H * 4)
    for (x0, y0, x1, y1) in rects:
        for y in range(y0, y1):
            for x in range(x0, x1):
                edge = x < x0 + 3 or x >= x1 - 3 or y < y0 + 3 or y >= y1 - 3
                if fill or edge:
                    i = (y * W + x) * 4
                    px[i:i + 4] = bytes(rgba)
    write_png(path, W, H, px)

# --------------------------------------------------------------------------- tools


def run(cmd, **kw):
    print("+", " ".join(str(c) for c in cmd), flush=True)
    subprocess.run([str(c) for c in cmd], check=True, **kw)


def ffmpeg_still(out, color, seconds, boxes):
    vf = ",".join(f"drawbox=x={x0}:y={y0}:w={x1 - x0}:h={y1 - y0}:color=white@0.35:t=fill" for x0, y0, x1, y1 in boxes) or "null"
    run(["ffmpeg", "-loglevel", "error", "-y",
         "-f", "lavfi", "-i", f"color=c={color}:s={W}x{H}:r=30000/1001:d={seconds}",
         "-f", "lavfi", "-i", f"sine=f=330:r=48000:d={seconds}",
         "-vf", vf, "-target", "ntsc-dvd", "-aspect", "4:3", "-ac", "2", "-shortest", out])


def ffmpeg_motion(out, seconds, boxes):
    vf = ",".join(f"drawbox=x={x0}:y={y0}:w={x1 - x0}:h={y1 - y0}:color=white@0.35:t=fill" for x0, y0, x1, y1 in boxes) or "null"
    run(["ffmpeg", "-loglevel", "error", "-y",
         "-f", "lavfi", "-i", f"testsrc2=s={W}x{H}:r=30000/1001:d={seconds}",
         "-f", "lavfi", "-i", f"sine=f=550:r=48000:d={seconds}",
         "-vf", vf, "-target", "ntsc-dvd", "-aspect", "4:3", "-ac", "2", "-shortest", out])


def ffmpeg_title(out, seconds, tones):
    cmd = ["ffmpeg", "-loglevel", "error", "-y",
           "-f", "lavfi", "-i", f"testsrc=s={W}x{H}:r=30000/1001:d={seconds}"]
    for f in tones:
        cmd += ["-f", "lavfi", "-i", f"sine=f={f}:r=48000:d={seconds}"]
    cmd += ["-map", "0:v"]
    for i in range(len(tones)):
        cmd += ["-map", f"{i + 1}:a"]
    cmd += ["-target", "ntsc-dvd", "-aspect", "4:3", "-ac", "2", "-shortest", out]
    run(cmd)


def spumux(work, name, base_mpg, buttons):
    """buttons: list of (name, rect, nav dict)."""
    rects = [b[1] for b in buttons]
    button_png(work / f"{name}_img.png", rects, (255, 255, 255, 255), False)
    button_png(work / f"{name}_hl.png", rects, (255, 220, 0, 255), True)
    button_png(work / f"{name}_sel.png", rects, (255, 40, 40, 255), True)
    lines = ['<subpictures format="NTSC"><stream>',
             f'<spu start="00:00:00.00" image="{name}_img.png" highlight="{name}_hl.png" select="{name}_sel.png" force="yes">']
    for bname, (x0, y0, x1, y1), nav in buttons:
        attrs = "".join(f' {k}="{v}"' for k, v in nav.items())
        lines.append(f'<button name="{bname}" x0="{x0}" y0="{y0}" x1="{x1}" y1="{y1}"{attrs}/>')
    lines += ["</spu>", "</stream></subpictures>"]
    (work / f"{name}.spu.xml").write_text("\n".join(lines))
    out = work / f"{name}.mpg"
    with open(base_mpg, "rb") as fin, open(out, "wb") as fout:
        run(["spumux", "-s", "0", f"{name}.spu.xml"], stdin=fin, stdout=fout, cwd=work,
            env={**os.environ, "VIDEO_FORMAT": "NTSC"})
    return out


def column(n, x0=220, x1=500, y=120, h=50, gap=20):
    return [(x0, y + i * (h + gap), x1, y + i * (h + gap) + h) for i in range(n)]


def vertical_nav(names):
    nav = {}
    for i, n in enumerate(names):
        nav[n] = {"up": names[i - 1], "down": names[(i + 1) % len(names)]}
    return nav

# --------------------------------------------------------------------------- discs


def disc_basic(work):
    """VMGM warning still (3 s timeout) -> VTSM root still menu (Play/Scenes/Audio/Extras),
    looping motion scene menu, audio setup menu with timeout, 2 titles, cell command, GPRM counter."""
    ffmpeg_still(work / "warn_bg.mpg", "0x400000", 1, [])
    root_r = column(4)
    ffmpeg_still(work / "root_bg.mpg", "0x203060", 1, root_r)
    scene_r = column(4)
    ffmpeg_motion(work / "scenes_bg.mpg", 3, scene_r)
    audio_r = column(2)
    ffmpeg_still(work / "audio_bg.mpg", "0x206030", 1, audio_r)
    ffmpeg_title(work / "title1.mpg", 9, [440, 880])
    ffmpeg_title(work / "title2.mpg", 4, [660])

    rn = ["play", "scenes", "audio", "extras"]
    nav = vertical_nav(rn)
    spumux(work, "root", work / "root_bg.mpg", [(n, r, nav[n]) for n, r in zip(rn, root_r)])
    sn = ["ch1", "ch2", "ch3", "back"]
    nav = vertical_nav(sn)
    spumux(work, "scenes", work / "scenes_bg.mpg", [(n, r, nav[n]) for n, r in zip(sn, scene_r)])
    an = ["main", "commentary"]
    nav = vertical_nav(an)
    spumux(work, "audio", work / "audio_bg.mpg", [(n, r, nav[n]) for n, r in zip(an, audio_r)])

    xml = """<dvdauthor>
  <vmgm>
    <fpc>jump vmgm menu 1;</fpc>
    <menus>
      <video format="ntsc" aspect="4:3"/>
      <pgc entry="title" pause="3">
        <vob file="warn_bg.mpg"/>
        <post>jump titleset 1 menu;</post>
      </pgc>
    </menus>
  </vmgm>
  <titleset>
    <menus>
      <video format="ntsc" aspect="4:3"/>
      <audio lang="en"/>
      <pgc entry="root">
        <pre>g1 = g1 + 1;</pre>
        <vob file="root.mpg" pause="inf"/>
        <button name="play">jump title 1;</button>
        <button name="scenes">jump menu 2;</button>
        <button name="audio">jump menu 3;</button>
        <button name="extras">jump title 2;</button>
      </pgc>
      <pgc entry="ptt">
        <vob file="scenes.mpg"/>
        <button name="ch1">jump title 1 chapter 1;</button>
        <button name="ch2">jump title 1 chapter 2;</button>
        <button name="ch3">jump title 1 chapter 3;</button>
        <button name="back">jump menu 1;</button>
        <post>jump menu 2;</post>
      </pgc>
      <pgc entry="audio" pause="5">
        <vob file="audio.mpg"/>
        <button name="main">audio = 0; jump menu 1;</button>
        <button name="commentary">audio = 1; jump menu 1;</button>
        <post>jump menu 1;</post>
      </pgc>
    </menus>
    <titles>
      <video format="ntsc" aspect="4:3"/>
      <audio lang="en"/>
      <audio lang="de"/>
      <pgc>
        <vob file="title1.mpg">
          <cell start="0" end="3" chapter="1"/>
          <cell start="3" end="6" chapter="1">g2 = g2 + 5;</cell>
          <cell start="6" chapter="1"/>
        </vob>
        <post>call menu;</post>
      </pgc>
      <pgc>
        <vob file="title2.mpg" chapters="0"/>
        <post>call menu;</post>
      </pgc>
    </titles>
  </titleset>
</dvdauthor>
"""
    (work / "disc.xml").write_text(xml)


DISCS = {"basic": disc_basic}


def pack_full_sidecar(video_ts: Path, out: Path):
    """Spike sidecar: original IFO/BUP + every VOB, STORE only, deterministic order and timestamps."""
    names = sorted(p.name for p in video_ts.iterdir())
    with zipfile.ZipFile(out, "w", compression=zipfile.ZIP_STORED) as z:
        for n in names:
            up = n.upper()
            prefix = "vob/" if up.endswith(".VOB") else "ifo/"
            info = zipfile.ZipInfo(prefix + up, date_time=(2000, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_STORED
            z.writestr(info, (video_ts / n).read_bytes())


def is_nav_pack(sector: bytes) -> bool:
    """NAV pack = pack header, system header, PCI (private stream 2, substream 0), DSI."""
    return (len(sector) == 2048 and sector[0:4] == b"\x00\x00\x01\xba"
            and sector[14:18] == b"\x00\x00\x01\xbb"
            and sector[38:42] == b"\x00\x00\x01\xbf" and sector[44] == 0x00
            and sector[1024:1028] == b"\x00\x00\x01\xbf" and sector[1030] == 0x01)


def skeleton_bytes(vob: bytes) -> bytes:
    """docs/FORMAT.md: 'DVDSKEL1', u32 version=1, u32 sectors, u32 navCount, 12 reserved bytes,
    then navCount records of (u32 LBA, 2048-byte NAV pack). Little-endian."""
    assert len(vob) % 2048 == 0
    sectors = len(vob) // 2048
    recs = []
    for lba in range(sectors):
        sec = vob[lba * 2048:(lba + 1) * 2048]
        if is_nav_pack(sec):
            recs.append(struct.pack("<I", lba) + sec)
    head = b"DVDSKEL1" + struct.pack("<III", 1, sectors, len(recs)) + b"\x00" * 12
    return head + b"".join(recs)


def pack_skeleton_sidecar(video_ts: Path, out: Path):
    """IFO/BUP + menu VOBs as-is, title VOBs (VTS_nn_k, k>=1) as skeletons."""
    names = sorted(p.name for p in video_ts.iterdir())
    with zipfile.ZipFile(out, "w", compression=zipfile.ZIP_STORED) as z:
        for n in names:
            up = n.upper()
            data = (video_ts / n).read_bytes()
            if up.endswith(".VOB") and up.startswith("VTS_") and up[7] != "0":
                name, data = "skel/" + up[:9] + "SKL", skeleton_bytes(data)
            else:
                name = ("vob/" if up.endswith(".VOB") else "ifo/") + up
            info = zipfile.ZipInfo(name, date_time=(2000, 1, 1, 0, 0, 0))
            info.compress_type = zipfile.ZIP_STORED
            z.writestr(info, data)


def main():
    out = Path(sys.argv[1]).resolve()
    wanted = sys.argv[2:] or list(DISCS)
    for name in wanted:
        work = out / f"{name}.work"
        work.mkdir(parents=True, exist_ok=True)
        DISCS[name](work)
        disc_dir = out / name
        if disc_dir.exists():
            subprocess.run(["rm", "-rf", str(disc_dir)], check=True)
        run(["dvdauthor", "-o", disc_dir, "-x", "disc.xml"], cwd=work, env={**os.environ, "VIDEO_FORMAT": "NTSC"})
        pack_full_sidecar(disc_dir / "VIDEO_TS", out / f"{name}.full.dvdmenu")
        pack_skeleton_sidecar(disc_dir / "VIDEO_TS", out / f"{name}.skel.dvdmenu")
        print(f"built {name}: {sorted(p.name for p in (disc_dir / 'VIDEO_TS').iterdir())}")


if __name__ == "__main__":
    main()
