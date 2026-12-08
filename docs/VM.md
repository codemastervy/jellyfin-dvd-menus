# The disc logic (VM) and how it follows playback

All DVD navigation is done by **libdvdnav** (pinned in native/versions.lock), inside `dvdnav-host`, one sandboxed
process per menu session. Nothing in this project re-implements the DVD virtual machine: when the disc does
something odd, it does it the way libdvdnav (VLC, mpv, Kodi) does.

## dvdnav-host protocol
One command per line on stdin (≤ 256 printable ASCII characters), one JSON line per reply on stdout.

| Command | Meaning |
|---|---|
| `INIT [menu=xx] [audio=xx] [sub=xx] [region=n]` | Open the disc with these language preferences (ISO 639-1) |
| `RUN` | Start at First Play and run until something can be shown |
| `ADVANCE t` | Let the current PGC play to PGC time t (90 kHz), running cell and post commands on the way |
| `SEEK t` | Jump to PGC time t inside the title (like a player's seek: commands of skipped cells don't run) |
| `KEY up/down/left/right/enter` | Remote keys on the current buttons |
| `SELECT n` / `ACTIVATE n` | Highlight / press button n (mouse, touch) |
| `MENU root/title/audio/sub/chapter/angle/escape` | Menu calls; `escape` = resume. r = 1 when the disc has no such menu |
| `STILLDONE` | A still frame's time is over (the client counts it) |
| `STATE`, `QUIT` | |

Reply: `{"r":0,"state":{...}}`. `r` = -2 for a bad command; a fatal reply (`{"r":-1,"fatal":...}`) ends the
process. State: phase (menu/play/still/stop/error), domain (FP/VMGM/VTSM/VTS), vts, title, part, pgcn, pgn,
cell, time (PGC time, 90 kHz), still, hop (a jump happened), aspect, audio, spu, angle(s), all 24 SPRMs and 16
GPRMs, the current VOBU's PTS range, and the buttons with their highlight data (rects, links, auto-action, colours,
HLI start/end PTS).

**Loop guard:** each command may read at most 400 000 blocks. A disc that loops without showing anything exits with
code 5; the plugin turns that into an error state for that session only. The plugin also kills the process if a
reply takes more than 3 s.

## Skeleton title VOBs
The sidecar keeps menus (IFOs + menu VOBs) whole, and of the title VOBs only the navigation packs at their real
sector addresses. libdvdnav only reads NAV packs and the IFOs to make decisions, so it walks the skeleton exactly as
the disc. CI proves this with dvdauthor discs: the same command scripts give identical state traces on the folder,
the full sidecar and the skeleton sidecar (tests/fidelity). `dvd-packager verify <movie.dvdmenu> --source <VIDEO_TS>`
does the same with random walks on your own rips.

## Following the movie (sync)
The server never runs a clock of its own for a title. Its libdvdnav only moves when a client reports the real
position of the MKV:

1. **Sync points.** With each title the client gets `SyncTicks`: every cell end and the title end, in MKV time.
   Clients report when playback passes one (web: `timeupdate` of jellyfin-web's video; TV: the player's position
   hook). Jellyfin's own PlaybackProgress/PlaybackStopped events (every ~10 s, plus pause/seek/stop) are used for
   every client too.
2. **Mapping.** The manifest holds, per title, each cell's DVD start/duration and its MKV start (verified by the
   packager against ffmpeg's chapters to within 1.5 frames, and the total within 1 s). An MKV time maps to a PGC
   time in the PGC the VM is in.
3. **Normal progress** → `ADVANCE` to the mapped PGC time: libdvdnav plays through the cells and runs their
   commands, as on a player.
4. **Drift detection.** Each report is compared with the prediction `last position + time since the last report`
   (frozen while paused). If they differ by more than 1.5 s without a seek flag, or the position went backwards,
   the movie jumped (a seek the client didn't flag, buffering, a chapter skip): the server re-anchors with `SEEK`
   to the reported time. As on a hardware player, commands of skipped cells don't run.
5. **Prediction** is only used to *schedule*: for clients that report rarely (the Android app's native player),
   when a sync point should have passed, the server advances there and checks again with the next real report.
   Worst case, a mid-title disc action comes one progress period (~10 s) late. Titles that end at the MKV end
   (the normal case) are exact: PlaybackStopped carries the final position.
6. **End / stop / Menu.** Played to the end (or within 3 s of it) → the disc continues with the title's post
   commands, usually back to a menu. Stopped earlier, or Menu pressed → the disc goes to its root menu (or title
   menu) with a resume point at the exact stop position; Resume restarts the MKV there with the current tracks.

## Known gaps
- Whatever libdvdnav doesn't do (it skips some rarely used commands, e.g. parental-level changes): see
  libdvdnav's own notes for the pinned version.
- **Button groups** (separate button sets for 4:3 / 16:9 letterbox / pan-scan): overlays are rendered per
  display mode; the session uses "normal" for 4:3 discs and "wide" for 16:9. Letterbox/pan-scan on a 4:3 TV is
  not offered.
- **Angles** and seamless branching: one MKV per reachable title, angle 1.
- **Still cells inside a title** (e.g. a 2 s hold between scenes): the MKV has no hold (ffmpeg's dvdvideo demuxer
  plays straight through), so the movie goes on; when the reported position passes the still the server ends it and
  libdvdnav continues, so the following cells and their commands still run (tested on the "complex" disc).
- **Preferred audio language**: libdvdnav leaves SPRM1 unset (15) when a disc doesn't choose; like a player, the
  plugin then takes the title's stream in the viewer's audio language (SPRM16), else the lowest stream.
- Menus inside a title (a title domain still with buttons, rare) are shown as the MKV paused, without highlights.
- Mid-title track changes by the disc reach the client only at the next title start.
- Blu-ray (HDMV) is out of scope. HDMV menus are IG streams with their own button/page model and a different
  command set; supporting them would need libbluray's HDMV VM in the helper, IG decoding into overlays, and BD-J
  would stay unsupported.
