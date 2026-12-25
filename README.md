# DVD Menus for Jellyfin

Ripped DVDs keep their **original disc menus**: the disc's own menu video and music, its highlights, arrow-key
navigation and logic (Play, Scenes, Extras, Audio and Subtitle setup, timeouts, "play all"). Titles play as normal
MKVs in your usual player, and the Menu key goes back to the disc menu, like a DVD player.

Unofficial; not affiliated with the Jellyfin project. DVD-Video only, for discs you own. No decryption in the plugin.

| Client | How |
|---|---|
| Jellyfin web (browser) | "Disc menu" button on the movie page; arrows, Enter, mouse or touch; **M** = disc menu during the movie |
| Official iPhone/iPad and Android apps | same as web (they run jellyfin-web) |
| Home Media TV app (Android TV) | native player, D-pad; Menu/Guide or long-press Back = disc menu |
| Swiftfin, Findroid, Kodi, official Android TV app, DLNA | play the MKV normally (no menus) |

In the disc menu: arrows and **Enter**, **1-9** to pick a button, **M** disc menu, **T** title menu, **F** full screen,
**Esc** to leave. **Options** (bottom bar) lets each user make Play open the disc menu and skip warnings and trailers;
the choice is kept on the server for all their devices. The disc is told your Jellyfin audio and subtitle languages.

Normal **Play is never changed** unless you turn that option on: the MKVs are ordinary files, and CI checks that playback is byte-identical with
the plugin on and off.

## How it works

```
DVD ─► arm-dvdmenus (ARM + small patch): whole-disc backup (dvdbackup -M), checked, handed over atomically
     ─► dvd-packager: Movie (Year).mkv + extras/*.mkv + Movie (Year).dvdmenu
     ─► Jellyfin + "DVD Menus" plugin: the disc's logic runs in real libdvdnav (sandboxed helper),
        the client shows the menu clip + highlights and plays the MKVs
```

- `.dvdmenu` is one zip next to the movie: original IFOs, menu VOBs, menu clips (H.264 + MPEG-2), highlight
  images, and the title VOBs as *skeletons* (navigation packs only, a few MB). See [docs/FORMAT.md](docs/FORMAT.md).
- The disc logic is **libdvdnav itself**, running in `dvdnav-host`, a small static helper shipped inside the plugin,
  one sandboxed process per menu session (seccomp, no network, read-only to that one file, memory/CPU limits,
  killed on timeout). A crash ends only that menu session. See [docs/VM.md](docs/VM.md) and [SECURITY.md](SECURITY.md).
- The server follows the client's real movie position (seek, pause, chapter skip); it has no clock of its own.

## Install

### 1. Plugin

Dashboard → Plugins → Repositories → add:

```
https://codemastervy.github.io/jellyfin-dvd-menus/manifest.json
```

Install **DVD Menus** and **File Transformation** (for the web button), restart Jellyfin. Jellyfin 12.4,
linux-x64 (the official container works as is; the helper needs no extra packages).

### 2. Packager for discs you already ripped

```
docker run --rm --read-only --cap-drop ALL --security-opt no-new-privileges -u 1000:1000 \
  -v /path/to/rips:/in:ro -v /srv/media/movies:/movies -v /opt/dvd-packager/work:/work \
  ghcr.io/codemastervy/dvd-packager:latest \
  convert "/in/MOVIE/VIDEO_TS" --library /movies --name "Movie (2003)" --dry-run
```

Drop `--dry-run` to write. ISO images work too. Free space and files already in the library are checked before the
long work starts. Re-running is safe (it skips finished discs and resumes interrupted ones). `--hevc` re-encodes the video with Intel QSV (add `--device /dev/dri`).

Check a package against the disc it came from (the same test CI runs, on your own rip, nothing leaves the machine):

```
docker run --rm ... ghcr.io/codemastervy/dvd-packager:latest \
  verify "/movies/Movie (2003)/Movie (2003).dvdmenu" --source "/in/MOVIE/VIDEO_TS" --walks 200
```

After a disk problem or a move to another server, `check /movies` reads every `.dvdmenu` again (checksums, and whether
the MKVs it needs are there) and lists what is damaged. It changes nothing.

### 3. Ripping with ARM

`arm/docker-compose.yml` runs `ghcr.io/codemastervy/arm-dvdmenus` (ARM 2.25.0 with one small patch) and the
packager in watch mode. Use it **instead of** the plain ARM container:

```
cp arm/.env.example .env      # set your folders (same ones ARM already uses)
docker compose -f arm/docker-compose.yml up -d
```

- DVDs: backed up whole with `dvdbackup -M` + libdvdcss into `raw/.partial-…`, retried on read errors, checked
  (every VOB as long as the IFOs say, and libdvdnav opens the disc), then renamed into `raw/dvdmenus-inbox/`.
  A disc that never reads completely goes to `raw/dvdmenus-failed/` and ARM marks the job failed and notifies
  you; nothing half-read is ever packaged.
- Box sets: discs that ARM gives the same title become `Show (2005)`, `Show (2005) - Disc 2`, and so on.
- Stopping the containers while a disc is being converted is fine: it stays in the inbox and continues at the next start.
- Blu-ray: stock ARM (MakeMKV + HandBrake, QSV).
- `DVD_MENUS=0`: DVDs go back to stock ARM (MakeMKV + HandBrake MKV), same image.

Changes to an existing `arm-install.sh`-style setup:

1. Image: `automaticrippingmachine/automatic-ripping-machine` → `ghcr.io/codemastervy/arm-dvdmenus`, with the version from
   the compose file.
2. Add the `dvd-packager` service from the compose file; it needs ARM's media folder (`raw/` inside it) and your
   Jellyfin movies folder.
3. Keep ports `8086:8080`, `/dev/sr0`, `/dev/dri`, and your ARM volumes and UID/GID as they are.

### Updates

Everything is pinned (base images by digest, libdvdnav/libdvdread/FFmpeg by sha256, actions by SHA). CI rebuilds
weekly and Dependabot proposes updates; images and plugin versions are published only after every test passes,
so a broken upstream never reaches your server. Plugin updates are in the dashboard.

The two images stay on the version in `DVDMENUS_VERSION` until you change it, so nothing new runs with ARM's full access
to the server without you choosing it. To update: open Packages on this repo's GitHub page, copy the newest `sha-…` tag
(both images have the same ones) into `.env`, then `docker compose pull && docker compose up -d`. To go back, put the
old one in again.

## Testing

Every commit: fidelity traces (the same libdvdnav states on the original disc folder, the full sidecar and the
skeleton sidecar) on generated test discs (dvdauthor + spumux, no commercial data): a basic disc, a complex NTSC
disc (two title sets, 16:9, subtitles, a still cell inside a title, chained titles, register logic, three scene
pages) and a PAL disc with two menu languages. Then the plugin against the real Jellyfin 12.4 container (access
rules, hostile sidecars, a killed helper, unchanged normal playback) and the web player in Chrome and WebKit,
compared with ffmpeg's own render of the menu.

The parsers also get thousands of randomly damaged files, and the web player has its own tests against a pretend
server (`cd tests/web-tests && npm ci && npm run player`, a few seconds, no Docker).

Locally: `native/build-macos.sh` builds the helper for a Mac; `python3 tests/testdiscs/build.py <dir>` needs
dvdauthor and ffmpeg. See [CLAUDE.md](CLAUDE.md) for the project rules.

## Limits

Angles (angle 1 only), Blu-ray menus (HDMV, see docs/VM.md), and a still frame in the middle of a chapter inside
a title. Timed stills inside titles are not held (the movie plays on; the disc's logic continues correctly).
The Android app's native player reports its position about every 10 s, so a disc action in the middle of a
movie can be up to that late there (titles that end normally are exact).

## Credits and licence

GPL-2.0-or-later. Uses [libdvdnav and libdvdread](https://code.videolan.org/videolan) (GPL-2.0-or-later,
VideoLAN), [FFmpeg](https://ffmpeg.org) (GPL build), and builds on
[Automatic Ripping Machine](https://github.com/automatic-ripping-machine/automatic-ripping-machine) and
[Jellyfin](https://jellyfin.org).
