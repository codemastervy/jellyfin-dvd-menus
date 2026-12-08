# DVD Menus for Jellyfin — Design (v1, approved 2026-12-08)

## Context
Ripped DVDs in Jellyfin lose their menus, because ARM/MakeMKV keeps only the titles. The goal is to put a DVD in the drive and later get the disc's **own** menu in Jellyfin web, the official iPhone/Android apps (which use jellyfin-web in a webview) and my TV app. That means the same video, music, highlights, arrow navigation and logic. Titles play as normal MKVs, and the Menu key returns to the disc menu. Normal Play of the MKV must never change.

**Approved deviations from the brief (your answers, 2026-12-08)**
1. **The real libdvdnav/libdvdread runs on the server instead of a C# VM port.** It runs as a static linux-x64 helper process shipped inside the plugin and sandboxed per session. Your conditions: works in the stock 12.4 container (checked in CI); no network; read-only access to one `.dvdmenu`; memory/CPU limits; killed on timeout or crash; one process per session; sessions expire. A crash must never touch Jellyfin or normal Play.
2. **Skeleton title VOBs** (navigation packs only) are stored in the sidecar. CI must prove that libdvdnav produces identical states on skeleton and full discs, and the same check runs locally on your rips.
3. **The server timeline follows the client's real MKV position.** It has no clock of its own (see §6).
4. **Derived ARM image** `ghcr.io/codemastervy/arm-dvdmenus`, with a minimal patch, a `DVD_MENUS` switch and complete-before-handoff backups (see §8).
Everything else stays as in the brief: one session API, a thin native player per client, a sidecar, and MKVs that play without the plugin.

---

## 1. Research spike — findings

| # | Question | Finding | Consequence |
|---|---|---|---|
| 1 | dvdvideo demuxer in jellyfin-ffmpeg? | Upstream FFmpeg has had `dvdvideo` (needs `--enable-libdvdnav --enable-libdvdread`) since 7.0, with menu demuxing (`-menu 1 -menu_lu N -menu_vts N -pgc N -pg N`, menu_vts 0 = VMG) since 7.1. **jellyfin-ffmpeg v8.1.3-2 does not enable it**: no libdvdnav/libdvdread in `builder/scripts.d` or `debian/rules`. To confirm on the server: `docker exec jellyfin /usr/lib/jellyfin-ffmpeg/ffmpeg -hide_banner -demuxers \| grep dvd` (expect nothing). | The packager ships **its own static ffmpeg-dvd** (FFmpeg 8.x + pinned libdvdnav/libdvdread, CPU-only, no network protocols) for title and menu demuxing. It also includes **jellyfin-ffmpeg** (from Jellyfin's apt repo at build time) for the optional QSV HEVC encode. |
| 2 | ARM post-rip hook / DVD backup? | ARM latest is 2.25.0 (2025-11-25). `BASH_SCRIPT` is notification-only: `bash script "$title" "$body"` (utils.py:98), with no job path. `RIPMETHOD backup/backup_dvd` is honoured only for `disctype == "bluray"` (makemkv.py:760); DVDs always go MakeMKV-mkv or HandBrake. MakeMKV's own forum says **backup is Blu-ray-only**, so I plan to verify it in CI rather than rely on it. | Derived ARM image: **`dvdbackup -M` + libdvdcss is the primary DVD method**. A CI job also runs `makemkvcon backup --decrypt` on a dvdauthor ISO and records the result. If it unexpectedly works it becomes an option, not the default. The "watcher on ARM's raw folder" is the packager's inbox watcher: the patch writes into `raw/dvdmenus-inbox/`. |
| 3 | Do the official apps run jellyfin-web? | **iOS/iPadOS** `jellyfin-expo` 1.8.x uses `react-native-webview`, so it loads jellyfin-web. **Android** `jellyfin-android` 2.7.3 is a WebView, but its **default video player is ExoPlayer (native)**. Menus still run in the webview; titles may play natively. **Do not get the JS:** Swiftfin, Findroid, official Jellyfin Android TV, Kodi/JellyCon, Infuse, DLNA. They play the plain MKV. | Handoff must not depend on the web `<video>` element. I use the server **remote-control Play command** (below), which works for web, the iOS native player and Android ExoPlayer. |
| 4 | How to inject JS/CSS and add an item action | **File Transformation** (3.0.3.0, installed): transform `index.html` in memory to add `<script src="/DvdMenus/web/dvdmenus.js">`. The plugin serves the JS/CSS itself (embedded resources, anonymous, cache-busted by version). Reuse `WebInjector.cs` from jellyfin-direct-live (reflection API, retry after startup, warns instead of throwing). The item action comes from a MutationObserver on `#itemDetailPage` that adds a "Play with disc menu" button to `.mainDetailButtons`, after `GET /DvdMenus/Items/{id}`. JavaScript Injector is the fallback, documented but not used. | No jellyfin-web files on disk are touched. Uninstalling the plugin means no button. |
| 5 | Start a movie at time T with tracks X/Y, and know when it ends | Server: `ISessionManager.SendPlayCommand(sessionId, PlayRequest{ItemIds, StartPositionTicks, MediaSourceId, AudioStreamIndex, SubtitleStreamIndex, PlayCommand=PlayNow})`. jellyfin-web v12.4 `serverNotifications.js:150-160` passes all of these to `playbackManager.play`. `SendPlaystateCommand` (Stop/Seek/Pause) and `SendGeneralCommand` (SetAudioStreamIndex/SetSubtitleStreamIndex) work mid-title. End/position: `ISessionManager.PlaybackProgress` / `PlaybackStopped` events (PositionTicks, PlaySessionId, IsPaused). TV app: `PlaybackLauncher.launch(position)`, and I add forced audio/sub indexes (see §7). | One handoff path for web, iOS and Android. The TV uses its own launcher and reports exact positions itself. |

Also confirmed: libdvdread **7.1** has `DVDOpenFiles()` (custom filesystem callbacks, `dvd_filesystem.h`), and libdvdnav 7.x has `dvdnav_open_stream`, with an `open_files` MR (!48). **Step 0 verifies** which entry point the pinned libdvdnav release exposes. If `open_files` is missing, I carry that small upstream MR as a patch, pinned and reviewed.

---

## 2. Architecture

```
 DVD ─► arm-dvdmenus (ARM 2.25 + patch)
         DVD_MENUS=1: dvdbackup -M (libdvdcss) ─► raw/dvdmenus-inbox/.partial-<job> ─► verify ─► rename ─► <Title (Year)>/
         Blu-ray / DVD_MENUS=0: stock ARM (MakeMKV + HandBrake QSV)
                                      │
 dvd-packager (watches inbox; CLI for old VIDEO_TS/ISO)
   ifo/nav/spu parsers (C#) ─ helper explores menu graph ─ ffmpeg-dvd remux ─ [jellyfin-ffmpeg QSV HEVC]
   ─► staging ─► atomic move ─► /movies/Title (Year)/Title (Year).mkv + .dvdmenu + extras/*.mkv ─► Jellyfin scan
                                      │
 Jellyfin 12.4 + plugin "DVD Menus" (C#)
   SidecarIndex ─ SessionManager ─► 1 x dvdnav-host process per session (static C, libdvdnav, seccomp, rlimits)
   REST /DvdMenus/* ─ asset range server (stored zip entries) ─ SendPlayCommand/Playstate ─ PlaybackProgress/Stopped hooks
        │                                 │                                     │
   web player (jellyfin-web, iOS/Android webviews)            TV app DiscMenuFragment (Media3 + Compose)
```

Monorepo `codemastervy/jellyfin-dvd-menus` (public, GPL-2.0-or-later):
```
native/dvdnav-host/      C helper + pinned libdvdnav/libdvdread (versions.lock with sha256), musl static build
src/DvdMenus.Format/     C# shared: zip reader w/ limits, manifest + JSON Schema, IFO/NAV(PCI/DSI)/SPU parsers
src/DvdMenus.Packager/   .NET 10 console + Dockerfile (ffmpeg-dvd + jellyfin-ffmpeg)
src/Jellyfin.Plugin.DvdMenus/  plugin (net10.0, Jellyfin.Controller/Model 12.4.0), Web/ (js, css, dashboard page)
arm/                     Dockerfile FROM ARM@digest, patch/ (one module + tiny hook), tests/
tests/  testdiscs/ (dvdauthor+spumux generators)  fidelity/ (trace harness)  integration/ (real Jellyfin 12.4 in Docker)  web-tests/ (Playwright)  fuzz/
docs/ FORMAT.md, VM.md, DESIGN.md (this doc), schema/dvdmenu-1.schema.json
README.md SECURITY.md CLAUDE.md
```
Reused from jellyfin-direct-live: `Injection/WebInjector.cs`, `integration/` (docker-compose real 12.4 + `get-file-transformation.sh` + `run.py`), `web-tests/` Playwright setup, `tools/release/` (manifest + Pages).

---

## 3. `.dvdmenu` format (docs/FORMAT.md + JSON Schema, `formatVersion: 1`)

**A single zip file, not a folder.** Reasons:
- A folder of `.mp4` clips inside the movie folder would be scanned by Jellyfin as videos/extras. An unknown single-file extension is ignored.
- exFAT has no sparse files, so skeletons must be stored compactly anyway.
- One atomic file to write, hash, move and delete.
- **Media entries use STORE (no compression)**, so the plugin serves HTTP ranges straight from the entry's offset in the zip with no temp files. Small JSON/IFO entries may use deflate.

```
manifest.json            formatVersion, packager version, discId (libdvdread DVDDiscID md5 of IFOs) + sha256 of IFOs,
                         standard (PAL/NTSC), frameRate, aspect per domain, region mask, menu languages,
                         firstPlay/warning PGC hints (for "skip warnings"), title map, clip index, overlay index, sha256 per entry
ifo/VIDEO_TS.IFO, VTS_nn_0.IFO (+ .BUP)        original bytes
vob/VIDEO_TS.VOB, VTS_nn_0.VOB                 original menu VOBs (complete; usually 1–300 MB)
skel/VTS_nn_k.nav        title VOB skeleton: header + sorted (LBA, 2048-byte NAV pack) records + VOB sizes.
                         dvdnav-host serves these as virtual VOBs: NAV pack at its LBA, a valid MPEG-PS padding pack elsewhere
clips/m/<domain>-<vts>-<lu>-<pgc>.mpg          lossless MPEG-2 PS remux of the menu PGC (original audio)
clips/h/<...>.mp4        H.264 High, CRF 16, bwdif deinterlace, original SAR, AAC 256k, faststart, keyframe at every cell start
overlays/<pgc>/<hli>/<mode>/base.png           subpicture as the disc displays it (own SPU colours/contrast)
overlays/<pgc>/<hli>/<mode>/b<NN>-sel.png, b<NN>-act.png   button crops recoloured with HLI select/action colours+contrast
```
- `titleMap[]`: `{ttn, vts, vtsTtn, pgcs:[{pgcn, cells:[{cellId, angle, firstSector, lastSector, dvdStart, dvdDur, mkvStart}]}], chapters:[{ptt, pgcn, pgn, mkvTime}], file:"Title (Year).mkv" | "extras/…mkv", streams:{audio:[{dvdStream, lang, mkvOrder}], subp:[{dvdStream, mode, lang, forced, mkvOrder}]}}`. Keyed by **real DVD title numbers** from the IFO; MakeMKV numbering is never used.
- `clips[]`: domain/vts/lu/pgc, cells with `[start,end)` in clip time, still time (0–254 s, 255 = infinite), VOBU still flags, loop (derived from the PGC's post command linking to itself).
- `overlays[]`: per PGC, each **HLI segment** (hli_s_ptm…hli_e_ptm mapped to clip time, because button sets change during animated menus) × each **display mode** (4:3, wide, letterbox, pan-scan). Button rects in 720×480/576 coordinates, nav links, auto-action flag, button groups.
- Pixel colours: the PGC's YCrCb CLUT, converted with BT.601 limited range. Alpha = contrast/15.

## 4. dvdnav-host (native helper)
- C, ~1 kLoC. Statically linked with musl against **pinned** libdvdnav/libdvdread tarballs (sha256 in `versions.lock`, credited in NOTICE). Built in CI for linux-x64 (arm64 optional later). Shipped in the plugin zip at `runtimes/linux-x64/dvdnav-host`.
- Startup:
  1. Plugin execs it with argv `[path]`; the path comes from the server-side index, never from a request.
  2. It opens the `.dvdmenu` read-only and validates the zip.
  3. It sets `PR_SET_NO_NEW_PRIVS`, rlimits (AS 256 MB, CPU 30 s cumulative, NOFILE 8, FSIZE 0, NPROC 0, CORE 0).
  4. It installs a **seccomp allowlist** (read/pread64/lseek on the open fds, write to stdout/stderr, mmap/munmap/brk/mremap, futex, clock_gettime, exit_group, rt_sigreturn). Any other syscall kills it: no open, no socket, no exec.
  5. libdvdread then sees a virtual filesystem through `DVDOpenFiles` callbacks backed by zip entries and skeletons.
- Protocol: length-prefixed JSON over stdin/stdout. Requests: `init{menuLang,audioLang,subLang,region,skipWarnings}`, `key{dir|enter|menu:root/title/audio/sub/chapter|resume}`, `activate{n}`, `advance{domain,toClipTime|toMkvTime, reason: tick|seek|end}`, `state`. Response: full state + `syncPoints` (times at which the server must hear from the client).
- **Loop guard:** each request stops after N=200 000 libdvdnav blocks or 2 s wall time. Over the limit means the state becomes `error:loop`, the session ends, and the client offers "Play normally". The plugin also kills the process on a 3 s request timeout, on a crash, on EOF and on session expiry.
- In-title fast path: within a cell, `dvdnav_sector_search` jumps to the VOBU nearest the target. Cell and PGC transitions always come from natural block reads, so libdvdnav itself runs cell, post and pre commands. A seek follows hardware-player semantics: commands of skipped cells don't run.
- Fidelity = real libdvdnav. Gaps are libdvdnav's own (documented in docs/VM.md with the upstream version), plus §6 sync limits.

## 5. Plugin "DVD Menus" (C#, Jellyfin 12.4.0, net10.0)
- **SidecarIndex**: on library scan (`ILibraryPostScanTask`) and item add/update, it finds `<video basename>.dvdmenu` beside each Movie/Video item. It validates the zip + manifest (limits below) and keeps the index in the plugin's data folder (itemId → path, discId, mtime). **It never writes item metadata.** "Has DVD menu" is served from `/DvdMenus/Items/{id}`. An optional admin toggle adds a "Disc menu" tag for filtering (off by default).
- **Sessions**: per user, max 2 per user and 8 total. Idle expiry 15 min in menu and 6 h in play (refreshed by progress events). Memory-bounded (one host process ≈ <64 MB, capped). Session ids are random 128-bit and bound to userId + deviceId.
- **API** (all `[Authorize]`; each call checks `IUserManager`/`ILibraryManager.GetItemById(id, user)` visibility):
  - `GET  /DvdMenus/Items/{itemId}` → `{hasMenu, defaultToMenu, skipWarnings}`
  - `POST /DvdMenus/Sessions {itemId, client:"web"|"tv", jfSessionId?}` → `{sessionId, version, state}`
  - `GET  /DvdMenus/Sessions/{id}?sinceVersion=n&wait=25` (long-poll)
  - `POST /DvdMenus/Sessions/{id}/Input {key | button, clipTime}`
  - `POST /DvdMenus/Sessions/{id}/Sync {event: tick|seek|pause|resume|ended|stopped|menu, positionTicks, playSessionId}`
  - `DELETE /DvdMenus/Sessions/{id}`
  - `GET  /DvdMenus/Assets/{itemId}/{entry}`: only entries listed in the manifest. Range requests, ETag = entry sha256.
  - `GET/POST /DvdMenus/UserSettings` (default to disc menu; per-disc skip warnings)
  - Admin: `GET /DvdMenus/Discs`, `POST /DvdMenus/Discs/Rescan`, `GET /DvdMenus/Discs/{id}/Check` (runs host walk)
  - Anonymous static: `/DvdMenus/web/dvdmenus.{js,css}` (no data)
- **State DTO**:
  - `MENU`: clip URLs (h264 + mpeg2), cell window, still/loop/timeout, display mode, buttons (rect, nav, autoAction), highlighted, overlay URLs for the current HLI segment, `hliValidUntil`.
  - `PLAY`: itemId, mediaSourceId, startTicks, endTicks?, audioStreamIndex, subtitleStreamIndex (−1 = off, forced flag), syncPoints.
  - `ENDED`, `ERROR{fallback:"play"}`.
  - SPRM1/2 → Jellyfin `MediaStream.Index`: manifest `mkvOrder` matched to the item's MediaStreams of that type, in file order.
- **Handoff (web/iOS/Android)**: on PLAY the server calls `SendPlayCommand` to the requesting Jellyfin session. On PlaybackStopped/Progress from that session and playSessionId, it feeds `advance`. Mid-title track changes from the disc (rare) go through SendGeneralCommand.
- **Dashboard page**: disc list (title, discId, menus, titles, warnings), "Open menu" (the same web player in a dialog), rescan, run check.

### Web player (`dvdmenus.js`, vanilla ES2020, no CDN, no build-time deps beyond esbuild)
- Fullscreen overlay above the item page. `<video>` plays the h264 clip, with `loop`/still handling driven by state. `<img>` layers for base + button overlays are positioned by mapping 720×480/576 storage coordinates → display aspect (4:3/16:9, letterbox/pan-scan per display mode) → `object-fit: contain` rect.
- Input: arrows/Enter/Escape/Backspace/M/T, mouse hover = select + click = activate, touch tap = select + activate. Highlight moves optimistically from nav links; the server's answer is authoritative and the client snaps on a mismatch. An auto-hiding bar holds Menu / Title / Audio / Subtitles / Exit.
- During PLAY in the jellyfin-web player, a "Disc menu" button is injected into the video OSD and the `M` key works. When jellyfin-web's own `<video>` is present (web, iOS without native player), its `timeupdate` gives precise syncPoint reports.
- After the title, jellyfin-web returns to the item page and the overlay reopens from the live session.

## 6. Sync — server follows the client's MKV position
- The host's title timeline only moves on `advance(toMkvTime)` from client reports. It never extrapolates on its own.
- Position sources, best first:
  1. TV app: exact player position, reported at every syncPoint and on seek/pause/stop.
  2. Web: `<video>.currentTime` at syncPoints.
  3. Every client: Jellyfin PlaybackProgress/Stopped events (≈10 s period + pause/seek/stop events).
- **syncPoints** = MKV times where the disc does something: end of a cell with a cell command, a still cell inside a title, a PGC that ends before the MKV ends, end of title (post commands → usually back to a menu), angle/branch points. The client must report at or just after each.
- **Drift detection**: each report carries the position plus a client monotonic timestamp. The server keeps `lastPos` and `lastAt` and predicts `lastPos + (now − lastAt)` while playing. Two kinds of disagreement are drift:
  - (a) A report differs from the prediction by more than 1.5 s without a seek/pause event. Example: hidden seek or buffering. The server **re-anchors**: the host does `advance(seek)` to the reported time, after which the next syncPoint is recomputed.
  - (b) The DVD↔MKV map disagrees. The packager guarantees the map is within one frame per cell by checking ffmpeg-dvd's chapter/cell timestamps against IFO cell playback times. A package fails if it is off.
- Clients without precise reports (Android app with native ExoPlayer) use the prediction only to *schedule* an action, e.g. `Stop` at a PGC end that falls mid-MKV. The action is confirmed or corrected by the next real event. Worst case: an action is up to one progress period late. This is documented as a known limit; titles ending at MKV end (the normal case) are exact via PlaybackStopped.
- Seek = re-anchor (hardware-player semantics). Chapter skip in the player arrives as a seek; if it lands on a chapter start, the host uses `dvdnav_part_search` so PG-boundary logic matches.
- Pause: the prediction freezes. Stop/Back mid-title = DVD Menu with a resume point; Menu→Resume restarts the MKV at the stored position with current tracks.

## 7. TV app PR (jellyfin-custom-tv, branch `feature/dvd-menus`)
- `homemedia/dvdmenu/DvdMenuClient.kt`: OkHttp + `HomeMediaHttp.authHeaders`, separate `DvdMenus/` base. Presence is detected with `GET DvdMenus/Items/{id}` (404 ⇒ plugin absent, cached like `PluginClient.detect`).
- `ui/itemdetail/FullDetailsFragment.java` `addButtons()` (≈line 770): adds a hidden "Disc menu" `TextUnderButton`, shown after the async check and listed in `actionsList` (≈1133). When the user's default is "disc menu", Play opens it. When the item page opens, it preloads the root clip (Media3 `DefaultPreloadManager` / OkHttp cache).
- `homemedia/dvdmenu/DiscMenuFragment.kt` (Compose in ComposeView, destination in companion object like `ChannelGridFragment.kt:53`):
  - ExoPlayer with `REPEAT_MODE_ONE` / still handling. It prefers the MPEG-2 clip when a hardware MPEG-2 decoder exists, else h264.
  - Compose `Canvas` draws the highlight bitmaps with the same coordinate mapping as the web.
  - D-pad goes to the VM via a pure `DvdMenuKeyMap` (pattern of `LiveTvPlayerKeys.kt`, with Kotest tests): OK = activate, Menu/Guide or long-press Back = DVD menu, Back = exit.
- Play: `PlaybackLauncher.launch(position)` with **new forced audio/subtitle index** fields in `VideoQueueManager`, consumed in `PlaybackController.play()`/`buildExoPlayerOptions` (≈411–681, today audio is only by language) and in `VideoPlayerFragment` (rewrite player).
- Return: the player pops back to `DiscMenuFragment` (`navigationRepository.goBack()`). `onResume` sends `Sync{ended|stopped|menu, exact position}`.
- `CustomPlaybackOverlayFragment.onKey` (≈489/564): when a disc session is active, Menu/Guide → close with `menu`.
- No second VM; the same API as the web.

## 8. Packager + ARM
**dvd-packager** (.NET 10, image `ghcr.io/codemastervy/dvd-packager`, runs as 1000:3000, read-only rootfs, cap_drop ALL, no-new-privileges, `/dev/dri` + render group only for QSV, network: only the Jellyfin URL on the LAN)
- Pipeline (each step writes a checkpoint in `/state/<discId>/`, so a run is resumable and idempotent by discId + options hash; `--dry-run` prints the plan, names and title map without writing):
  1. Open the VIDEO_TS or ISO (ISO via DiscUtils.Udf, read-only) and parse the IFOs (C#, tests first).
  2. Explore with dvdnav-host: walk every button from FirstPlay/root menus breadth-first, with a bound on steps, to find **reachable titles**. Classify them: main feature (target of "Play", else longest), extras (others reachable, ≥ 30 s), warnings (FirstPlay chain before the root menu, recorded for "skip warnings").
  3. Remux titles with ffmpeg-dvd `-f dvdvideo -title N -angle 1 -preindex 1`: chapters, all audio + subtitle streams with languages/forced flags, `-c copy`. Optionally run jellyfin-ffmpeg QSV HEVC on the video stream only (your HandBrake settings mapped to `hevc_qsv` args; audio/subs copied, timestamps kept).
  4. Build the title map and verify the MKV chapter times against the IFO cell times (±1 frame).
  5. Menus: for each menu PGC, run ffmpeg-dvd `-menu 1 -menu_lu -menu_vts -pgc` → MPEG-2 PS copy + H.264. Parse NAV PCI/HLI + SPU packets → overlay PNGs (own SPU decoder, tests first).
  6. Skeletons: write NAV packs of title VOBs.
  7. Write the zip into staging (same filesystem) → fsync → atomic rename. MKVs and extras are written the same way: `Movie (2003)/Movie (2003).mkv`, `.dvdmenu`, and `Movie (2003)/extras/<Disc extra name or "Extra NN">.mkv`.
  8. `POST /Library/Media/Updated` with an API key you create (optional; without it Jellyfin's scheduled/realtime scan picks it up).
- CLI: `dvd-packager convert <VIDEO_TS|ISO> --name "Movie (2003)" [--hevc] [--dry-run] [--force]`, `watch /inbox`, `verify <movie.dvdmenu> [--source VIDEO_TS]` (the local fidelity mode, §9).
- No shell: all child processes are started with argv arrays; names are sanitised.

**arm-dvdmenus** (`arm/`): `FROM automaticrippingmachine/automatic-ripping-machine@sha256:<digest>`
- `arm/patch/arm_dvdmenus.py` holds all logic. `arm/patch/hook.patch` is a ~5-line change in `arm_ripper.py`: `if DVD_MENUS and disctype == "dvd": return arm_dvdmenus.backup(job)`. It is applied with `patch --fuzz=0`; any reject fails the build. Nothing is pushed, and the server keeps the last good tag (`:latest` only moves after all tests pass).
- `backup(job)`:
  1. `dvdbackup -M -i <dev> -o raw/dvdmenus-inbox/.partial-<jobid>`, retried up to 3 passes on read errors.
  2. Verify: every VOB's size matches the IFO sector extents, and dvdnav-host opens it and walks all PGCs.
  3. Write `job.json` (title, year, imdb, label).
  4. `rename` → `raw/dvdmenus-inbox/<Title (Year)>-<jobid>/`. On failure, move to `raw/dvdmenus-failed/`, send an ARM notification, set the job status to failed, and never hand off.
- `DVD_MENUS=0` (env) = stock ARM. Blu-ray is untouched (MakeMKV + HandBrake QSV).
- CI: build → unit tests of the module → apply-patch test against the pinned and the newest ARM tag (clear failure message) → `dvdbackup` on a dvdauthor ISO → `makemkvcon backup --decrypt` on the same ISO (result recorded in docs).
- Compose + `arm-install.sh` changes: **I need your arm-install.sh** (it isn't on the Mac). The compose will use the same 8086:8080 ports and volumes, `/dev/sr0` + `/dev/dri`, and add `DVD_MENUS=1` and the shared inbox mount for dvd-packager.

## 9. Testing (tests before code for IFO/NAV/SPU parsers and the host protocol)
- **Test discs in CI** (`tests/testdiscs/*.xml` → dvdauthor + spumux + ffmpeg-generated MPEG-2):
  - VMGM + VTSM menus; multi-page scene selection; audio menu (2 audio streams) and subtitle menu (2 subp) that set SPRM1/2; GPRM logic (counters, compare, jump tables); a still menu with timeout; a looping motion menu; FirstPlay warning chain; 4:3 and 16:9 with letterbox/pan-scan subpicture streams; a title with cell commands mid-title; an extras submenu; PAL + NTSC.
  - No commercial data ever.
- **Fidelity traces:** a scripted key/time sequence is run through a reference harness that links stock libdvdnav on the **full** test disc. The same sequence goes through dvdnav-host on the **skeleton** sidecar, then through the plugin API. All three traces must match: domain, title/pgc/cell, PTT, SPRMs/GPRMs, buttons, still times, return-to-menu.
- **Local mode:** `dvd-packager verify movie.dvdmenu --source /path/VIDEO_TS` runs the same comparison on your own rips (random + exhaustive-button walks) and reports mismatches. No data leaves the machine.
- **Visual:** Playwright (Chromium + WebKit) renders the web player for each menu/state/display mode. The comparison frame comes from ffmpeg-dvd (VOB frame + SPU overlay via the `overlay` filter using decoded palette). Pass = SSIM ≥ 0.98 and button rects within 1 px.
- **Sandbox/integration:** real `jellyfin/jellyfin:12.4.0` container in CI with File Transformation and the plugin installed. It checks that the helper runs (static, no extra packages), that seccomp blocks socket/open (the test asks the helper to try, expecting SIGSYS), that a killed or crashing helper ends only the session, and that **normal PlaybackInfo/stream of the MKV is byte-identical with the plugin on and off**. A full menu → play → end → menu flow is checked via API + Playwright.
- **Fuzzing:** SharpFuzz on the C# zip/manifest/IFO/NAV/SPU parsers; libFuzzer (or AFL++) on dvdnav-host with mutated IFOs/skeletons; corpus from the test discs. Runs 10 min per PR, 1 h weekly.
- TV app: Kotest units (key map, coordinate mapping, state reducer) + the existing CI. A manual check on the TCL is done only after you say so.

## 10. Security (SECURITY.md)
- Every endpoint needs a Jellyfin session and item visibility checks. Sessions are bound to user + device. Assets are only served for manifest-listed entries of items the user can see.
- Sidecars are hostile:
  - Zip: no zip64 tricks, ≤ 20 000 entries, manifest ≤ 2 MB, total ≤ 8 GB, entry names `[a-z0-9/_.-]`, no `..`/absolute/duplicates, STORE or deflate only. Compression ratio ≤ 100:1; sha256 is checked on the first read of each entry.
  - The plugin never extracts to disk, so zip slip is impossible by construction.
- Native code runs only in the sandboxed helper (seccomp allowlist, rlimits, no fds but the sidecar, killed on timeout). The packager is unprivileged. No shell-outs with user input. No telemetry, no CDNs, no outbound calls (the plugin makes no HTTP calls at all).

## 11. Updates / CI
- Plugin through a GitHub Pages manifest (reusing `tools/release`). Packager and arm-dvdmenus images on ghcr, built by CI with a weekly rebuild and a keepalive commit.
- Actions are pinned by SHA. Dependabot covers nuget/npm/gradle/docker/actions; minor/patch auto-merge only after green CI.
- libdvdnav/libdvdread/FFmpeg/musl are pinned in `versions.lock`. A weekly job checks upstream tags and opens a PR.
- Your server only pulls.

## 12. Build order (stop for your review at ★)
0. Spike in code: build the static dvdnav-host against pinned libs, confirm the `DVDOpenFiles`/`open_files` path, run it in the 12.4 container with seccomp. Generate the first dvdauthor disc. ★
1. Format lib: zip reader + limits, manifest schema, IFO parser (tests first), NAV/SPU parsers (tests first). FORMAT.md.
2. dvdnav-host protocol + sandbox + skeleton virtual FS. Fidelity harness (full vs skeleton) green in CI. ★
3. Packager: titles, menus, overlays, map verification, watch/CLI/dry-run, Dockerfile. ★ (run on a test disc and show output)
4. Plugin: index, sessions, API, assets, handoff, sync, dashboard. Integration test on real 12.4.
5. Web player + Playwright visual tests. ★ (screenshots)
6. ARM image + compose. ★
7. TV app PR. ★
8. Docs (README, VM.md, SECURITY.md, CLAUDE.md with "fidelity traces must pass before every commit; never break normal MKV playback"), release workflow, Pages.
- Commits: small, authored as you, no co-author trailer.

## 13. Open questions
1. **arm-install.sh**: please paste it (or its path on the server) so the compose matches your volumes and HandBrake QSV settings. The same HEVC settings feed `--hevc`.
2. **TV series discs** (episodes in one title / play-all PGCs): v1 = movies + their extras only. Series → later?
3. **Seamless branching / multi-angle** (e.g. theatrical vs director's cut sharing cells): v1 writes one MKV per reachable title (some duplicate video). OK?
4. **Jellyfin API key for the packager's scan trigger**: you create it and put it in the packager's env file. Or skip it and rely on the scheduled scan?
5. **Android app with native ExoPlayer**: mid-MKV disc actions can be up to one progress period late (§6). Accept, or tell users to pick "Web player" in that app's settings for disc-menu titles?
6. **Default to disc menu**: per user (as briefed). Also an admin default for new users?

## Verification (end-to-end)
- In CI: unit + fuzz + fidelity traces (full vs skeleton vs API), real 12.4 integration (helper runs, sandbox holds, MKV playback unchanged), Playwright visual SSIM. ARM image patch/dvdbackup tests.
- On your server: pull images, install the plugin from the Pages repo, run `dvd-packager convert` on one existing VIDEO_TS (dry-run first), then `verify --source`.
- Then insert a disc → ARM → packager → "Play with disc menu" on web, iPhone and TCL. Navigate, play the movie, a scene and an extra, switch audio/subs from the disc's setup menu, press Menu mid-movie and resume. Normal Play still plays the MKV as before.

---

## 14. As built: deviations from this design (2026-12-08)
| Planned | Built | Why |
|---|---|---|
| Length-prefixed JSON protocol for dvdnav-host | One-line commands, one JSON line per reply (docs/VM.md), at most 256 printable characters per command | Simpler to fuzz and to read in traces; the same strictness |
| Zip with STORE media and deflated JSON | STORE only, no zip64 (so a sidecar is ≤ 4 GiB), sha256 per entry in an extra field | One code path for reads and ranges; no decompression bombs at all |
| Sidecar index kept by a library scan task | Found on demand next to the item (`<movie>.dvdmenu`, or the parent's for `extras/`), cached by size and mtime | Nothing to keep in sync, nothing written to Jellyfin's data |
| dvd-packager image with a static ffmpeg + jellyfin-ffmpeg from apt | Built FROM the pinned Jellyfin image (its jellyfin-ffmpeg does the QSV encode); ffmpeg-dvd built in the same image with static libdvdnav/libdvdread/x264 | Same drivers and ffmpeg as the server, no extra apt repo |
| libdvdnav entry point to be checked | 7.0.0 has no `dvdnav_open_files`: three small patches in native/patches (open_files, read registers, position in menus) | The helper reads the sidecar through callbacks, never the file system |
| ISO via DiscUtils | Own minimal ISO 9660 reader (read-only) | No extra dependency; dvdauthor/genisoimage ISOs and DVD-Video ISOs are plain ISO 9660 + UDF bridge |
| Admin "Rescan"/"Check" buttons | Dashboard shows the disc list, why a sidecar was rejected, helper/sandbox and web status; `dvd-packager verify` is the check | The plugin never needs a rescan (on-demand index) |
| TV: preload of the root clip | Not done; the menu opens with ExoPlayer's normal buffering (the clip is a few MB on the LAN) | No cache layer in the app for it; see the PR |
| TV: disc titles in whatever player is set | Always the built-in player | Only it reports positions back |
| Fuzzing in CI (libFuzzer, SharpFuzz) | Not built yet: the parsers have hostile-input unit tests, the host has the instruction/block limit and the sandbox tests | Time; listed as open work in README |
| Release workflow, Pages manifest, ghcr publish, Dependabot, weekly rebuild | See README › Updates (workflows in .github/) | |
- **Titles with stills inside** (found with the "complex" test disc): FFmpeg 8.1's dvdvideo demuxer ends a title
  at its first still. The packager remuxes such titles in chapter ranges cut after each still
  (`-chapter_start/-chapter_end`), checks each piece's length against the IFO, and joins them with the concat
  demuxer plus an ffmetadata file holding the disc's chapter marks. The MKV has no hold at the still; the session
  ends the still when the movie passes it (VM.md). A still in the middle of a chapter fails the package clearly.
