#!/usr/bin/env python3
"""What each scenario must do on the reference (folder) trace: compare.sh proves the sidecars match the folder,
this proves the disc logic itself did what the test disc was built to do. Usage: expect.py <trace-dir>
Each check: (scenario, which reply, fields). Which = index, -1 for the last, or "any". Fields: phase, domain, vts,
title, pgcn, cell, still, btn (highlighted button), nb (buttons on screen), audio, spu, s1/s2 (SPRM1/2), gN (GPRM N),
time (90 kHz)."""
import json
import os
import sys

CHECKS = [
    # basic
    ("basic-idle", 2, dict(phase="still", domain="VMGM", still=3)),  # the warning: a 3 s still
    ("basic-idle", -1, dict(domain="VTSM", pgcn=1, nb=4)),
    ("basic-play-main", "any", dict(phase="play", title=1)),
    ("basic-extras", "any", dict(phase="play", title=2)),
    # complex: first play sets g0=7 and goes through the logo PGC, which sets g1=g0+1, then the grid menu
    ("complex-first-play-logo", 1, dict(domain="VMGM", pgcn=2, g0=7)),
    ("complex-first-play-logo", -1, dict(domain="VMGM", pgcn=1, g1=8, nb=6)),
    # grid: right, right, down, left, up, left, left from 1 -> 2,3,6,5,2,1,3
    ("complex-grid-nav", -1, dict(domain="VMGM", btn=3)),
    ("complex-grid-nav", 5, dict(btn=6)),
    # main title: 2 s still cell (cell 3), the cell command on cell 4 counts g4, the end goes back to the root menu
    ("complex-main-full", "any", dict(phase="still", title=1, cell=3, still=2)),
    ("complex-main-full", -1, dict(domain="VTSM", vts=1, pgcn=1, g4=1, nb=6)),
    # seeking over the cell command does not run it
    ("complex-seek-over-cellcmd", -1, dict(domain="VTSM", g4=0)),
    ("complex-seek-back-still", "any", dict(phase="still", cell=3)),
    # scene page 1, button 2 = chapter 2
    ("complex-scene-ch2", "any", dict(phase="play", title=1, cell=2)),
    # pages 1 -> 2 -> 3 by "next", page 3 button 2 plays title 3, which returns to the root menu
    ("complex-scenes-pages", "any", dict(domain="VTSM", pgcn=3)),
    ("complex-scenes-pages", "any", dict(domain="VTSM", pgcn=4)),
    ("complex-scenes-pages", "any", dict(phase="play", title=3)),
    ("complex-scenes-pages", -1, dict(domain="VTSM", pgcn=1)),
    # setup: VMGM "setup" sets g5; "remember" sets g3 so the root pre-command highlights button 4; audio2 sets audio 1
    ("complex-setup-highlight-audio", 6, dict(domain="VTSM", pgcn=1, g5=1, btn=1)),
    ("complex-setup-highlight-audio", 12, dict(domain="VTSM", pgcn=1, g3=1, btn=4)),
    ("complex-setup-highlight-audio", 16, dict(domain="VTSM", pgcn=1, g3=0, btn=1, s1=1)),
    ("complex-setup-highlight-audio", -1, dict(phase="play", title=1, audio=1)),
    # subtitles: fr = stream 1 shown, then off
    ("complex-subs-fr-off", "any", dict(phase="play", title=1, spu=1, s2=65)),
    ("complex-subs-fr-off", -1, dict(phase="play", s2=0)),
    # chained titles 2 -> 3 -> root menu
    ("complex-chain", 4, dict(phase="play", title=2)),
    ("complex-chain", 5, dict(phase="play", title=3)),
    ("complex-chain", -1, dict(domain="VTSM", pgcn=1)),
    # 16:9 title set: the motion menu times out into its title, which calls the VMGM title menu
    ("complex-wide-timeout-autoplay", "any", dict(domain="VTSM", vts=2, nb=2)),
    ("complex-wide-timeout-autoplay", "any", dict(phase="play", vts=2, title=4)),
    ("complex-wide-timeout-autoplay", -1, dict(domain="VMGM", pgcn=1, still=255)),
    ("complex-wide-back-to-top", -1, dict(domain="VMGM", pgcn=1)),
    # resume after the root menu continues the title from the cell it was in
    ("complex-resume", 10, dict(phase="play", title=1, cell=2)),
    ("complex-top-from-title", 5, dict(domain="VMGM", pgcn=1)),
    ("complex-touch-and-menus", -1, dict(domain="VTSM")),
    # PAL: the German menu is its own language unit (4 buttons), the English one has 3
    ("pal-lang-en-chapter2", 1, dict(domain="VTSM", nb=3)),
    ("pal-lang-en-chapter2", "any", dict(phase="play", title=1, cell=2)),
    ("pal-lang-de-audio", 1, dict(domain="VTSM", nb=4)),
    ("pal-lang-de-audio", -1, dict(phase="play", title=1)),
    ("pal-de-only-button", -1, dict(phase="play", title=1, cell=2)),
    ("pal-lang-missing-falls-back", 1, dict(domain="VTSM", nb=3)),
]


def fields(st):
    s = st["state"]
    b = s.get("buttons") or {}
    out = dict(phase=s["phase"], domain=s["domain"], vts=s["vts"], title=s["title"], pgcn=s["pgcn"], cell=s["cell"],
               still=s["still"], btn=s["sprm"][8] // 1024, nb=b.get("n", 0), audio=s["audio"], spu=s["spu"],
               s1=s["sprm"][1], s2=s["sprm"][2], time=s["time"])
    out.update({f"g{i}": v for i, v in enumerate(s.get("gprm", []))})
    return out


def main():
    d = sys.argv[1]
    fail = 0
    for name, which, want in CHECKS:
        path = os.path.join(d, name + ".ref")
        if not os.path.exists(path):
            print(f"FAIL {name}: no trace"); fail = 1; continue
        states = [fields(json.loads(l)) for l in open(path) if l.startswith("{") and '"state"' in l]
        pick = states if which == "any" else [states[which]] if -len(states) <= which < len(states) else []
        ok = any(all(f.get(k) == v for k, v in want.items()) for f in pick)
        if ok:
            print(f"ok   {name}[{which}] {want}")
        else:
            fail = 1
            got = pick[0] if len(pick) == 1 else None
            print(f"FAIL {name}[{which}] want {want}" + (f" got { {k: got.get(k) for k in want} }" if got else ""))
    sys.exit(fail)


if __name__ == "__main__":
    main()
