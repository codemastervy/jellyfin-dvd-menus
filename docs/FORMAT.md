# The `.dvdmenu` sidecar, format version 1

A `.dvdmenu` file sits next to the movie it belongs to:

```
Movie (2003)/
  Movie (2003).mkv          main title, plays normally in every Jellyfin client
  Movie (2003).dvdmenu      this file
  extras/Making Of.mkv      other titles reachable from the disc menu
```

Jellyfin ignores the unknown extension, so the folder stays a normal movie folder.
Delete the `.dvdmenu` and nothing else changes.

## Container

A **zip archive** with tighter rules than plain zip. The DVD Menus plugin (`src/DvdMenus.Format/Sidecar/SidecarArchive.cs`) and the native helper (`native/dvdnav-host/zipvfs.c`) enforce exactly the same rules, and reject the whole file if any rule fails:

| Rule | Why |
|---|---|
| Every entry is **stored** (method 0, no compression). | Clips are served as HTTP byte ranges straight from the file, with no temp files. |
| No zip64, the whole file is under 4 GiB. | Simpler parser. Menus plus skeletons are small: usually 50–800 MB. |
| No archive or entry comments; the end record is the last 22 bytes. | The end record sits at a fixed place, so nothing can be hidden after it. |
| At most 20 000 entries; `manifest.json` at most 2 MiB. | Bounded memory. |
| Names match `[A-Za-z0-9/_.-]`, at most 128 characters, with no `..`, no `//` and no leading or trailing `/`. | Zip slip is impossible. The plugin never extracts anything to disk anyway. |
| No duplicate names (case-insensitive) and no overlapping entry data. | One name always means the same bytes. |
| No encryption, no data descriptors that disagree with the central directory. | |

The packager writes every entry with a fixed timestamp (2000-01-01), so identical input gives an identical file.
It also records each entry's sha256 in a central-directory extra field (id `0x4D44`, 32 bytes).
The plugin uses that hash as the ETag.

## Entries

| Entry | Content |
|---|---|
| `manifest.json` | See below. |
| `ifo/VIDEO_TS.IFO`, `ifo/VIDEO_TS.BUP`, `ifo/VTS_nn_0.IFO`, `ifo/VTS_nn_0.BUP` | The disc's IFO files, byte for byte. |
| `vob/VIDEO_TS.VOB`, `vob/VTS_nn_0.VOB` | The menu VOBs, byte for byte (only when the disc has them). |
| `skel/VTS_nn_k.SKL` (k = 1…9) | A **skeleton** of each title VOB file (below). |
| `clips/h/<clip>.mp4` | Each menu PGC as H.264 + AAC (MP4, faststart), for every client. |
| `clips/m/<clip>.mpg` | Optional: the same PGC as untouched MPEG-2 program stream, for clients with a hardware MPEG-2 decoder. |
| `overlays/<clip>/c<cell>-<hli>/<mode>/base.png`, `bNN-sel.png`, `bNN-act.png` | Subpicture and button highlight images. |

The native helper sees the archive as a read-only DVD: `ifo/X` and `vob/X` become `VIDEO_TS/X`, and `skel/VTS_nn_k.SKL` becomes `VIDEO_TS/VTS_nn_k.VOB`.
libdvdnav therefore reads the menus exactly as on the disc.

### Title VOB skeleton

A title VOB holds the movie itself, often several GB, which the MKV already has.
libdvdnav only needs the **NAV packs** (one per VOBU, about two per second) to run the disc's logic.
The skeleton keeps those at their original sector numbers:

```
offset 0   "DVDSKEL1"
       8   u32 version = 1            (little endian)
      12   u32 sectors                size of the VOB file in 2048-byte sectors, <= 524288
      16   u32 navCount               <= 2 000 000
      20   12 zero bytes
      32   navCount x { u32 lba ; 2048-byte NAV pack }, lba strictly increasing and < sectors
```

A NAV pack is a sector with a pack header, a system header (`00 00 01 BB` at byte 14), PCI (`00 00 01 BF` at 38, substream `00` at 44) and DSI (`00 00 01 BF` at 1024, substream `01` at 1030).
Reading any other sector returns a valid MPEG-PS padding pack.
CI proves that libdvdnav produces byte-identical traces on the full disc, the full sidecar and the skeleton sidecar (`tests/fidelity/`).
`dvd-packager verify --source` runs the same check on your own rips.

## manifest.json

Schema: [`schema/dvdmenu-1.schema.json`](schema/dvdmenu-1.schema.json). Unknown fields are rejected.
All times are **90 kHz ticks** (integers).
All coordinates are in the disc's stored frame (720×480 NTSC, 720×576 PAL), before aspect correction.

```jsonc
{
  "formatVersion": 1,
  "packager": "1.0.0",
  "discId": "9f2c…",                 // sha256 over the IFO files (name order), hex
  "discTitle": "MOVIE_2003",         // the volume label, if known
  "standard": "NTSC",                // or "PAL"
  "frameWidth": 720, "frameHeight": 480,
  "menuLanguages": ["en"],           // menu language units, in disc order
  "titles": [{
    "ttn": 1, "vts": 1, "vtsTtn": 1, // real DVD title numbers (never MakeMKV's numbering)
    "file": "Movie (2003).mkv",      // or "extras/Name.mkv"; relative to this file's folder
    "kind": "main",                  // main | extra | warning
    "duration": 8100000,
    "chapters": [{ "ptt": 1, "pgcn": 1, "pgn": 1, "mkvTime": 0 }],
    "cells": [{ "pgcn": 1, "cell": 1, "dvdStart": 0, "dvdDuration": 270000, "mkvStart": 0 }],
    "audio": [{ "dvdStream": 0, "lang": "en", "mkvOrder": 0 }],
    "subpictures": [{ "dvdStream": 0, "lang": "en", "mkvOrder": 0, "forced": false }]
  }],
  "clips": [{
    "id": "vtsm-1-en-1", "domain": "vtsm", "vts": 1, "lang": "en", "pgcn": 1,
    "h264": "clips/h/vtsm-1-en-1.mp4", "mpeg2": "clips/m/vtsm-1-en-1.mpg",
    "duration": 90000, "stillTime": 0, "loop": false, "aspect": "4:3",
    "cells": [{ "cell": 1, "start": 0, "end": 90000, "still": 255 }]   // clip time = PGC time
  }],
  "overlays": [{
    "clip": "vtsm-1-en-1", "cell": 1, "hliStart": 0, "mode": "normal",  // normal | wide | letterbox | panscan
    "base": "overlays/vtsm-1-en-1/c1-0/normal/base.png",
    "buttons": [{ "n": 1, "x0": 220, "y0": 120, "x1": 500, "y1": 170,
                  "select": "overlays/…/b01-sel.png", "action": "overlays/…/b01-act.png" }]
  }]
}
```

* `cells[].mkvStart` maps DVD time to MKV time. The packager checks it against the IFO cell playback times (±1 frame) and refuses to write a sidecar that is off.
* `audio[].mkvOrder` / `subpictures[].mkvOrder` map the disc's stream numbers (SPRM 1 / SPRM 2) to the MKV's tracks. The plugin then turns them into Jellyfin `MediaStream.Index` values.
* An overlay belongs to one **highlight segment** (the HLI of a NAV pack, identified by its cell and `hli_s_ptm`), because animated menus change their buttons over time.
  `base.png` is the subpicture as the disc shows it, full frame.
  `bNN-sel.png` and `bNN-act.png` are crops of the button rectangle, recoloured with the HLI select and action colours, as a DVD player shows them.
  Colours come from the PGC's YCrCb palette (BT.601, limited range), and alpha = contrast / 15.
* Button **groups**: v1 stores group 1 only, matching what libdvdnav reports (see `VM.md`).

## Versioning

`formatVersion` changes only for changes that old readers cannot handle; the plugin rejects versions it does not know, and the movie then plays normally.
New optional fields would also need a new version, because unknown fields are rejected on purpose.

## What is never in a sidecar

* No decrypted title video (the MKV has it).
* No CSS keys and no decryption code: the plugin and helper only read what the packager wrote.
* No commercial disc data in this repository: tests use discs generated in CI by dvdauthor and spumux.
