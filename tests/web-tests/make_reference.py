#!/usr/bin/env python3
"""Reference frame for the visual test, made only with ffmpeg: the held root menu frame decoded from the disc itself
(FFmpeg's dvdvideo demuxer on the ISO, not our clip), with the subpicture and the selected button 1 laid on it,
scaled to the 640x480 the browser test uses (4:3).
usage: make_reference.py <movie.dvdmenu> <disc.iso> <outdir> <docker image with ffmpeg-dvd>"""
import json
import os
import subprocess
import sys
import zipfile

sidecar, iso, outdir, image = sys.argv[1:5]
os.makedirs(outdir, exist_ok=True)
os.chmod(outdir, 0o777)  # the image runs as uid 1000
z = zipfile.ZipFile(sidecar)
m = json.loads(z.read("manifest.json"))
clip = next(c for c in m["clips"] if c["id"] == "vtsm-1-1-1")
ov = [o for o in m["overlays"] if o["clip"] == clip["id"] and o["mode"] == "normal"]
ov = sorted(ov, key=lambda o: (o["cell"], o["hliStart"]))[-1]  # the segment that holds at the end
for name in (ov["base"], ov["buttons"][0]["select"]):
    with open(os.path.join(outdir, os.path.basename(os.path.dirname(name)) + "-" + os.path.basename(name)), "wb") as f:
        f.write(z.read(name))
base = os.path.join(outdir, "normal-base.png")
sel = os.path.join(outdir, "normal-" + os.path.basename(ov["buttons"][0]["select"]))
b = ov["buttons"][0]
W, H, FW, FH = 640, 480, m["frameWidth"], m["frameHeight"]
x, y = round(b["x0"] * W / FW), round(b["y0"] * H / FH)
w, h = round((b["x1"] - b["x0"] + 1) * W / FW), round((b["y1"] - b["y0"] + 1) * H / FH)
run = ["docker", "run", "--rm", "--entrypoint", "/usr/local/bin/ffmpeg-dvd",
       "-v", f"{os.path.abspath(os.path.dirname(iso))}:/in:ro", "-v", f"{os.path.abspath(outdir)}:/out", image, "-v", "error", "-y"]
subprocess.run(run + ["-f", "dvdvideo", "-menu", "1", "-menu_vts", "1", "-menu_lu", "1", "-pgc", "1",
                      "-i", "/in/" + os.path.basename(iso), "-vf", f"scale={W}:{H}:flags=bicubic,setsar=1", "-update", "1",
                      "/out/frame.png"], check=True)
subprocess.run(run + ["-i", "/out/frame.png", "-i", "/out/normal-base.png", "-i", "/out/" + os.path.basename(sel), "-filter_complex",
                      f"[1]scale={W}:{H}:flags=bicubic[b];[2]scale={w}:{h}:flags=bicubic[s];[0][b]overlay=0:0[x];[x][s]overlay={x}:{y}",
                      "/out/root-menu-reference.png"], check=True)
print("reference:", os.path.join(outdir, "root-menu-reference.png"), "button 1 at", (x, y, w, h))
