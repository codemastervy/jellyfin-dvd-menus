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

W, H = 720, 480  # current format (set_format)
FMT = "ntsc"


def set_format(fmt):
    global W, H, FMT
    FMT = fmt
    W, H = (720, 576) if fmt == "pal" else (720, 480)


def rate():
    return "25" if FMT == "pal" else "30000/1001"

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


def _boxes(boxes):
    return ",".join(f"drawbox=x={x0}:y={y0}:w={x1 - x0}:h={y1 - y0}:color=white@0.35:t=fill" for x0, y0, x1, y1 in boxes) or "null"


def ffmpeg_still(out, color, seconds, boxes, aspect="4:3", tone=330):
    run(["ffmpeg", "-loglevel", "error", "-y",
         "-f", "lavfi", "-i", f"color=c={color}:s={W}x{H}:r={rate()}:d={seconds}",
         "-f", "lavfi", "-i", f"sine=f={tone}:r=48000:d={seconds}",
         "-vf", _boxes(boxes), "-target", f"{FMT}-dvd", "-aspect", aspect, "-ac", "2", "-shortest", out])


def ffmpeg_motion(out, seconds, boxes, aspect="4:3", src="testsrc2"):
    run(["ffmpeg", "-loglevel", "error", "-y",
         "-f", "lavfi", "-i", f"{src}=s={W}x{H}:r={rate()}:d={seconds}",
         "-f", "lavfi", "-i", f"sine=f=550:r=48000:d={seconds}",
         "-vf", _boxes(boxes), "-target", f"{FMT}-dvd", "-aspect", aspect, "-ac", "2", "-shortest", out])


def ffmpeg_title(out, seconds, tones, aspect="4:3"):
    cmd = ["ffmpeg", "-loglevel", "error", "-y",
           "-f", "lavfi", "-i", f"testsrc=s={W}x{H}:r={rate()}:d={seconds}"]
    for f in tones:
        cmd += ["-f", "lavfi", "-i", f"sine=f={f}:r=48000:d={seconds}"]
    cmd += ["-map", "0:v"]
    for i in range(len(tones)):
        cmd += ["-map", f"{i + 1}:a"]
    cmd += ["-target", f"{FMT}-dvd", "-aspect", aspect, "-ac", "2", "-shortest", out]
    run(cmd)


def subtitles(work, name, base_mpg, tracks):
    """Mux subtitle streams into a title: tracks = list of (start, end, rect) per stream (one caption each)."""
    cur = base_mpg
    for i, (start, end, rect) in enumerate(tracks):
        png = f"{name}_s{i}.png"
        button_png(work / png, [rect], (255, 255, 255, 255), True)
        (work / f"{name}_s{i}.xml").write_text(
            f'<subpictures format="{FMT.upper()}"><stream><spu start="{start}" end="{end}" image="{png}"/></stream></subpictures>')
        out = work / f"{name}_s{i}.mpg"
        with open(cur, "rb") as fin, open(out, "wb") as fout:
            run(["spumux", "-s", str(i), f"{name}_s{i}.xml"], stdin=fin, stdout=fout, cwd=work,
                env={**os.environ, "VIDEO_FORMAT": FMT.upper()})
        cur = out
    return cur


def spumux(work, name, base_mpg, buttons):
    """buttons: list of (name, rect, nav dict)."""
    rects = [b[1] for b in buttons]
    button_png(work / f"{name}_img.png", rects, (255, 255, 255, 255), False)
    button_png(work / f"{name}_hl.png", rects, (255, 220, 0, 255), True)
    button_png(work / f"{name}_sel.png", rects, (255, 40, 40, 255), True)
    lines = [f'<subpictures format="{FMT.upper()}"><stream>',
             f'<spu start="00:00:00.00" image="{name}_img.png" highlight="{name}_hl.png" select="{name}_sel.png" force="yes">']
    for bname, (x0, y0, x1, y1), nav in buttons:
        attrs = "".join(f' {k}="{v}"' for k, v in nav.items())
        lines.append(f'<button name="{bname}" x0="{x0}" y0="{y0}" x1="{x1}" y1="{y1}"{attrs}/>')
    lines += ["</spu>", "</stream></subpictures>"]
    (work / f"{name}.spu.xml").write_text("\n".join(lines))
    out = work / f"{name}.mpg"
    with open(base_mpg, "rb") as fin, open(out, "wb") as fout:
        run(["spumux", "-s", "0", f"{name}.spu.xml"], stdin=fin, stdout=fout, cwd=work,
            env={**os.environ, "VIDEO_FORMAT": FMT.upper()})
    return out


def column(n, x0=220, x1=500, y=120, h=50, gap=20):
    return [(x0, y + i * (h + gap), x1, y + i * (h + gap) + h) for i in range(n)]


def grid(cols, rows, x=80, y=100, w=170, h=80, gx=40, gy=40):
    return [(x + c * (w + gx), y + r * (h + gy), x + c * (w + gx) + w, y + r * (h + gy) + h) for r in range(rows) for c in range(cols)]


def grid_nav(names, cols):
    rows = (len(names) + cols - 1) // cols
    nav = {}
    for i, n in enumerate(names):
        r, c = divmod(i, cols)
        nav[n] = {"left": names[r * cols + (c - 1) % cols], "right": names[r * cols + (c + 1) % cols],
                  "up": names[((r - 1) % rows) * cols + c], "down": names[((r + 1) % rows) * cols + c]}
    return nav


def vertical_nav(names):
    nav = {}
    for i, n in enumerate(names):
        nav[n] = {"up": names[i - 1], "down": names[(i + 1) % len(names)]}
    return nav

# --------------------------------------------------------------------------- discs


def disc_basic(work):
    set_format("ntsc")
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


def disc_complex(work):
    """Everything at once (NTSC):
    VMGM: first-play code sets GPRMs and picks a menu; a 2x3 grid title menu (left/right/up/down) jumping into
          two title sets and straight to titles.
    Title set 1 (4:3): root menu whose pre-command picks the highlighted button from a GPRM (setup menu sets it),
          3-page scene selection with prev/next on left/right, subtitle menu (off/en/fr), audio via buttons,
          Resume and Top-menu buttons; main title with 6 chapters, a 2 s still cell mid-title, a cell command
          counter, 2 audio + 2 subtitle streams; two chained titles (2 -> 3 -> back to the menu).
    Title set 2 (16:9): a motion menu that auto-plays its title when it times out, title returns to the VMGM menu."""
    set_format("ntsc")
    # VMGM
    gr = grid(3, 2)
    ffmpeg_still(work / "vm_bg.mpg", "0x302040", 1, gr)
    ffmpeg_still(work / "vm_logo.mpg", "0x101010", 2, [])
    gn = ["main", "scenes", "setup", "chain", "wide", "subs"]
    nav = grid_nav(gn, 3)
    spumux(work, "vm", work / "vm_bg.mpg", [(n, r, nav[n]) for n, r in zip(gn, gr)])
    # TS1 root: 6 buttons in a column
    rr = column(6, y=60, h=48, gap=16)
    ffmpeg_still(work / "r_bg.mpg", "0x203060", 1, rr)
    rn = ["play", "scenes", "subs", "setup", "resume", "top"]
    nav = vertical_nav(rn)
    spumux(work, "r", work / "r_bg.mpg", [(n, r, nav[n]) for n, r in zip(rn, rr)])
    # scenes: 3 pages; each page 3 chapter buttons in a row + prev/next under
    pages = []
    for p in range(3):
        top = [(60 + i * 210, 140, 240 + i * 210, 260) for i in range(3)]
        bottom = [(60, 330, 300, 390), (420, 330, 660, 390)]
        ffmpeg_motion(work / f"sc{p}_bg.mpg", 2, top + bottom, src="testsrc" if p % 2 else "testsrc2")
        names = [f"c{p}{i}" for i in range(3)] + [f"prev{p}", f"next{p}"]
        nav = {names[0]: {"right": names[1], "left": names[2], "down": names[3]},
               names[1]: {"right": names[2], "left": names[0], "down": names[3]},
               names[2]: {"right": names[0], "left": names[1], "down": names[4]},
               names[3]: {"up": names[0], "right": names[4], "left": names[4]},
               names[4]: {"up": names[2], "left": names[3], "right": names[3]}}
        spumux(work, f"sc{p}", work / f"sc{p}_bg.mpg", [(n, r, nav[n]) for n, r in zip(names, top + bottom)])
        pages.append(names)
    # subtitle menu
    sr = column(3)
    ffmpeg_still(work / "s_bg.mpg", "0x404000", 1, sr)
    sn = ["off", "en", "fr"]
    nav = vertical_nav(sn)
    spumux(work, "s", work / "s_bg.mpg", [(n, r, nav[n]) for n, r in zip(sn, sr)])
    # setup menu: remember a highlight + audio choice
    ur = column(3)
    ffmpeg_still(work / "u_bg.mpg", "0x403030", 1, ur)
    un = ["hl_setup", "audio2", "done"]
    nav = vertical_nav(un)
    spumux(work, "u", work / "u_bg.mpg", [(n, r, nav[n]) for n, r in zip(un, ur)])
    # titles
    ffmpeg_title(work / "main_raw.mpg", 12, [440, 880])
    main = subtitles(work, "main", work / "main_raw.mpg",
                     [("00:00:01.00", "00:00:05.00", (100, 380, 620, 430)), ("00:00:02.00", "00:00:06.00", (100, 320, 620, 370))])
    (work / "main.mpg").write_bytes(Path(main).read_bytes())
    ffmpeg_title(work / "chain_a.mpg", 3, [500])
    ffmpeg_title(work / "chain_b.mpg", 3, [600])
    # TS2: widescreen motion menu that auto-plays
    wr = [(80, 360, 330, 420), (390, 360, 640, 420)]
    ffmpeg_motion(work / "w_bg.mpg", 4, wr, aspect="16:9")
    wn = ["wplay", "wback"]
    spumux(work, "w", work / "w_bg.mpg", [(wn[0], wr[0], {"left": "wback", "right": "wback"}), (wn[1], wr[1], {"left": "wplay", "right": "wplay"})])
    ffmpeg_title(work / "wide.mpg", 4, [700], aspect="16:9")

    def page_pgc(p):
        names = pages[p]
        if p < 2:
            chap = [f'<button name="{names[i]}">jump title 1 chapter {p * 3 + i + 1};</button>' for i in range(3)]
        else:  # last page: the two chained titles and back to the root menu
            chap = [f'<button name="{names[0]}">jump title 2;</button>', f'<button name="{names[1]}">jump title 3;</button>',
                    f'<button name="{names[2]}">jump menu 1;</button>']
        prev = f'<button name="{names[3]}">jump menu {2 + (p - 1) % 3};</button>'
        nxt = f'<button name="{names[4]}">jump menu {2 + (p + 1) % 3};</button>'
        return f"""      <pgc>
        <vob file="sc{p}.mpg"/>
        {''.join(chap)}
        {prev}{nxt}
        <post>jump menu {2 + p};</post>
      </pgc>
"""

    xml = f"""<dvdauthor>
  <vmgm>
    <fpc>g0 = 7; if (g0 == 7) jump vmgm menu 2; jump vmgm menu 1;</fpc>
    <menus>
      <video format="ntsc" aspect="4:3"/>
      <pgc entry="title">
        <vob file="vm.mpg" pause="inf"/>
        <button name="main">jump title 1;</button>
        <button name="scenes">jump titleset 1 menu entry ptt;</button>
        <button name="setup">g5 = 1; jump titleset 1 menu entry root;</button>
        <button name="chain">jump title 2;</button>
        <button name="wide">jump titleset 2 menu;</button>
        <button name="subs">jump titleset 1 menu entry subtitle;</button>
      </pgc>
      <pgc>
        <vob file="vm_logo.mpg"/>
        <post>g1 = g0 + 1; jump vmgm menu 1;</post>
      </pgc>
    </menus>
  </vmgm>
  <titleset>
    <menus>
      <video format="ntsc" aspect="4:3"/>
      <audio lang="en"/>
      <subpicture lang="en"/>
      <pgc entry="root">
        <pre>if (g3 == 1) button = 4096; else button = 1024;</pre>
        <vob file="r.mpg" pause="inf"/>
        <button name="play">jump title 1;</button>
        <button name="scenes">jump menu 2;</button>
        <button name="subs">jump menu 5;</button>
        <button name="setup">jump menu 6;</button>
        <button name="resume">resume;</button>
        <button name="top">jump vmgm menu entry title;</button>
      </pgc>
{page_pgc(0).replace('<pgc>', '<pgc entry="ptt">', 1)}{page_pgc(1)}{page_pgc(2)}      <pgc entry="subtitle">
        <vob file="s.mpg" pause="inf"/>
        <button name="off">subtitle = 0; jump menu 1;</button>
        <button name="en">subtitle = 64; jump menu 1;</button>
        <button name="fr">subtitle = 65; jump menu 1;</button>
      </pgc>
      <pgc entry="audio">
        <vob file="u.mpg" pause="inf"/>
        <button name="hl_setup">g3 = 1; jump menu 1;</button>
        <button name="audio2">audio = 1; g3 = 0; jump menu 1;</button>
        <button name="done">jump menu 1;</button>
      </pgc>
    </menus>
    <titles>
      <video format="ntsc" aspect="4:3"/>
      <audio lang="en"/>
      <audio lang="fr"/>
      <subpicture lang="en"/>
      <subpicture lang="fr"/>
      <pgc>
        <vob file="main.mpg">
          <cell start="0" end="2" chapter="1"/>
          <cell start="2" end="4" chapter="1"/>
          <cell start="4" end="6" chapter="1" pause="2"/>
          <cell start="6" end="8" chapter="1">g4 = g4 + 1;</cell>
          <cell start="8" end="10" chapter="1"/>
          <cell start="10" chapter="1"/>
        </vob>
        <post>call menu entry root;</post>
      </pgc>
      <pgc>
        <vob file="chain_a.mpg"/>
        <post>jump title 3;</post>
      </pgc>
      <pgc>
        <vob file="chain_b.mpg"/>
        <post>call menu entry root;</post>
      </pgc>
    </titles>
  </titleset>
  <titleset>
    <menus>
      <video format="ntsc" aspect="16:9" widescreen="nopanscan"/>
      <pgc entry="root">
        <vob file="w.mpg"/>
        <button name="wplay">jump title 1;</button>
        <button name="wback">jump vmgm menu entry title;</button>
        <post>jump title 1;</post>
      </pgc>
    </menus>
    <titles>
      <video format="ntsc" aspect="16:9" widescreen="nopanscan"/>
      <pgc>
        <vob file="wide.mpg"/>
        <post>call vmgm menu entry title;</post>
      </pgc>
    </titles>
  </titleset>
</dvdauthor>
"""
    (work / "disc.xml").write_text(xml)


def disc_pal(work):
    """PAL 720x576: two menu languages (en, de) with different root menus, 2 audio languages, one title with
    a chapter menu reached by button; the VMGM title menu is the language-less entry."""
    set_format("pal")
    rr = column(3, y=150)
    rd = column(4, y=150)  # the German menu has one more button ("Kapitel 2"), so tests can tell them apart
    ffmpeg_still(work / "en_bg.mpg", "0x204020", 1, rr, tone=300)
    ffmpeg_still(work / "de_bg.mpg", "0x402020", 1, rd, tone=400)
    rn = ["play", "chapters", "lang"]
    nav = vertical_nav(rn)
    spumux(work, "en", work / "en_bg.mpg", [(n, r, nav[n]) for n, r in zip(rn, rr)])
    dn = rn + ["ch2"]
    nav = vertical_nav(dn)
    spumux(work, "de", work / "de_bg.mpg", [(n, r, nav[n]) for n, r in zip(dn, rd)])
    cr = column(2, y=150)
    ffmpeg_still(work / "ch_bg.mpg", "0x202040", 1, cr)
    cn = ["ch1", "ch2"]
    nav = vertical_nav(cn)
    spumux(work, "ch", work / "ch_bg.mpg", [(n, r, nav[n]) for n, r in zip(cn, cr)])
    ffmpeg_title(work / "t.mpg", 6, [440, 660])

    def menus(lang):
        return f"""    <menus lang="{lang}">
      <video format="pal" aspect="4:3"/>
      <pgc entry="root">
        <vob file="{lang}.mpg" pause="inf"/>
        <button name="play">jump title 1;</button>
        <button name="chapters">jump menu 2;</button>
        <button name="lang">audio = {1 if lang == "en" else 0}; jump menu 1;</button>
{'        <button name="ch2">jump title 1 chapter 2;</button>' if lang == "de" else ''}
      </pgc>
      <pgc entry="ptt">
        <vob file="ch.mpg" pause="inf"/>
        <button name="ch1">jump title 1 chapter 1;</button>
        <button name="ch2">jump title 1 chapter 2;</button>
      </pgc>
    </menus>
"""

    xml = f"""<dvdauthor>
  <vmgm>
    <fpc>jump titleset 1 menu;</fpc>
  </vmgm>
  <titleset>
{menus("en")}{menus("de")}    <titles>
      <video format="pal" aspect="4:3"/>
      <audio lang="en"/>
      <audio lang="de"/>
      <pgc>
        <vob file="t.mpg">
          <cell start="0" end="3" chapter="1"/>
          <cell start="3" chapter="1"/>
        </vob>
        <post>call menu entry root;</post>
      </pgc>
    </titles>
  </titleset>
</dvdauthor>
"""
    (work / "disc.xml").write_text(xml)


DISCS = {"basic": disc_basic, "complex": disc_complex, "pal": disc_pal}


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
        run(["dvdauthor", "-o", disc_dir, "-x", "disc.xml"], cwd=work, env={**os.environ, "VIDEO_FORMAT": FMT.upper()})
        pack_full_sidecar(disc_dir / "VIDEO_TS", out / f"{name}.full.dvdmenu")
        pack_skeleton_sidecar(disc_dir / "VIDEO_TS", out / f"{name}.skel.dvdmenu")
        print(f"built {name}: {sorted(p.name for p in (disc_dir / 'VIDEO_TS').iterdir())}")


if __name__ == "__main__":
    main()
