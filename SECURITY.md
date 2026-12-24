# Security

Report problems privately through GitHub's "Report a vulnerability" (Security tab) of this repository.

## What the plugin promises
- **Every endpoint needs a valid Jellyfin session**, except the static web script and stylesheet (no data).
  The admin page needs an administrator.
- **Users only reach items they can already see.** Every call checks the item against the user
  (`IsVisible`); a title the disc jumps to is only played if the user can see that file's library item.
  "Not found" and "not allowed" look the same.
- A session id is random (128 bit) and bound to the user **and** device that opened it.
- Assets: only entries the manifest lists (clips and highlight images) of an item the user can see, read in place
  from the zip (never extracted, so no zip slip). HTTP ranges and ETags; `nosniff`.
- **No network calls.** No telemetry, no CDNs. The plugin talks to nobody; the web script loads only from your server.

## Sidecars are hostile input
- Zip: STORE only, no zip64, no comment, ≤ 20 000 entries, manifest ≤ 2 MiB, names `[A-Za-z0-9/_.-]` ≤ 128 chars,
  no `..` or `//`, no duplicates, no overlapping data, CRC + sha256 per entry checked before use.
- Manifest: strict JSON (unknown fields rejected, depth ≤ 16), every number range-checked, media file names
  only `X.mkv` or `extras/X.mkv` in the movie's folder.
- IFO / NAV / SPU parsers bound-check every read and fail with a format error; they are tested with truncated and
  random input.
- Libdvdnav only ever sees a sidecar inside **dvdnav-host**, one process per session:
  - seccomp allowlist (no open, no socket, no exec): only read/write on its existing descriptors, memory, time, exit;
  - rlimits: 256 MiB address space, CPU time, no core files, at most 8 descriptors, no new processes;
  - the sidecar is opened read-only before the sandbox closes; the environment is empty; the argv is fixed;
  - a block budget per command, so a looping disc can't spin; the plugin kills the process on a 3 s timeout,
    a crash or session expiry. A dead helper ends only its own session. Normal Play never involves it.
- Session limits: 2 per user and 8 per server by default; menus expire after 15 min idle, and a
  movie started from a menu after 6 h without a sign of its player. Closing the tab ends the session at once.

## Packager and ARM image
- dvd-packager runs as an unprivileged user with a read-only root, `cap_drop: ALL` and `no-new-privileges`.
  It starts programs only with argument arrays (no shell), and file names are sanitised.
- arm-dvdmenus adds dvdbackup and one Python module to ARM. The hook applies only on an exact match, otherwise
  the image is not built.

## Scope
DVD-Video discs you own. The plugin contains no decryption; ARM uses libdvdcss as it already does.
Never put commercial disc data in this repository or in issues.
