#!/usr/bin/env python3
"""Integration test: the plugin inside stock Jellyfin 12.4 (docker compose, see .github/workflows/ci.yml).

Media: media/movies/Test Disc (2026)/ from dvd-packager (MKV + .dvdmenu + extras) and media/movies/Broken Disc (2026)/
(the same MKV with a hostile .dvdmenu). Checks:
  - every endpoint needs a Jellyfin session; another user who can't see the movie gets 404 everywhere
  - the helper runs in the stock container (a session opens), menus, play hand-off, end of title -> back to the menu
  - assets: only manifest-listed entries, HTTP ranges, ETag; no path tricks
  - a killed helper ends only its session: Jellyfin keeps answering, the MKV still streams
  - a hostile sidecar is ignored (no menu), its MKV plays normally
  - normal playback is unchanged: PlaybackInfo and the first MiB of the static stream are identical with the plugin on and off
Writes state.json for the Playwright test.
"""
import hashlib
import json
import os
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request

BASE = os.environ.get("JF", "http://127.0.0.1:8096")
HERE = os.path.dirname(os.path.abspath(__file__))
PLUGIN_ID = "5b8f0d7e-2a41-4c39-9d0e-7c1f3e6a9b24"
USER, PASSWORD = "ci", "ci-password"
OTHER, OTHER_PASSWORD = "other", "other-password"
failures = []


def auth_header(device, token=None, client="CI"):
    h = f'MediaBrowser Client="{client}", Device="CI", DeviceId="{device}", Version="12.4.0"'
    return h + (f', Token="{token}"' if token else "")


def request(method, path, body=None, device="ci-api", token=None, headers=None, auth=True):
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(BASE + path, data=data, method=method)
    if auth:
        req.add_header("Authorization", auth_header(device, token))
    if data is not None:
        req.add_header("Content-Type", "application/json")
    for k, v in (headers or {}).items():
        req.add_header(k, v)
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return r.status, dict(r.headers), r.read()
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers), e.read()


def call(method, path, body=None, **kw):
    status, _, raw = request(method, path, body, **kw)
    if status >= 400:
        raise RuntimeError(f"{method} {path} -> {status} {raw[:300]!r}")
    return json.loads(raw) if raw else None


def check(name, ok, detail=""):
    print(("PASS " if ok else "FAIL ") + name + (f"  ({detail})" if detail and not ok else ""), flush=True)
    if not ok:
        failures.append(name)


def wait_up():
    for _ in range(150):
        try:
            urllib.request.urlopen(BASE + "/System/Info/Public", timeout=3).read()
            break
        except Exception:
            time.sleep(2)
    else:
        sys.exit("Jellyfin did not start")
    for _ in range(90):
        try:
            s, _, _ = request("GET", "/Startup/Configuration")
            if s != 503:
                return
        except urllib.error.URLError:
            pass  # the server can drop its port briefly while it finishes starting
        time.sleep(2)
    sys.exit("Jellyfin did not finish starting")


def setup():
    call("POST", "/Startup/Configuration", {"UICulture": "en-US", "MetadataCountryCode": "NZ", "PreferredMetadataLanguage": "en"})
    call("GET", "/Startup/User")
    call("POST", "/Startup/User", {"Name": USER, "Password": PASSWORD})
    call("POST", "/Startup/Complete")


def login(user, password, device):
    r = call("POST", "/Users/AuthenticateByName", {"Username": user, "Pw": password}, device=device)
    return r["AccessToken"], r["User"]["Id"]


def plugin_config(token, **changes):
    c = call("GET", f"/Plugins/{PLUGIN_ID}/Configuration", token=token)
    c.update(changes)
    call("POST", f"/Plugins/{PLUGIN_ID}/Configuration", c, token=token)
    return c


def kill_helpers():
    script = 'for p in /proc/[0-9]*; do if tr "\\0" " " < $p/cmdline 2>/dev/null | grep -q "dvdnav-host-[0-9a-f]* serve"; then kill -9 ${p#/proc/} && echo killed; fi; done'
    out = subprocess.run(["docker", "compose", "exec", "-T", "jellyfin", "sh", "-c", script], cwd=HERE, capture_output=True, text=True)
    return out.stdout.count("killed")


def wait_extras(token, uid, item_id, want):
    """Extras are attached while the movie's metadata refreshes, a little after the movie itself appears."""
    extras = []
    for _ in range(90):
        extras = call("GET", f"/Items/{item_id}/SpecialFeatures?userId={uid}", token=token) or []
        if len(extras) >= want:
            break
        time.sleep(2)
    return extras


def wait_scan(token):
    """Movies are listed before the scan is done, and it still changes them (such as the file date behind their ETag)."""
    for _ in range(90):
        if next(t for t in call("GET", "/ScheduledTasks", token=token) if t["Key"] == "RefreshLibrary")["State"] == "Idle":
            return True
        time.sleep(1)
    return False


def complex_checks(token, tv_token, uid, cx, pal):
    """The complex NTSC disc and the PAL disc through the real server: menus, extras, and the disc's audio and
    subtitle choices arriving as the right Jellyfin stream indexes of the real MKV."""
    dev = dict(token=tv_token, device="ci-tv")

    def held(st, sid):
        for _ in range(40):
            if st["Mode"] != "menu" or st["Menu"]["Buttons"]:
                return st
            m = st["Menu"]
            if m["Still"] >= 0:
                st = call("POST", f"/DvdMenus/Sessions/{sid}/Input", {"StillDone": True}, **dev)
            else:
                st = call("POST", f"/DvdMenus/Sessions/{sid}/Sync", {"Event": "tick", "ClipTime": m["NextSync"] or m["ClipDuration"]}, **dev)
        return st

    def press(sid, n):
        return call("POST", f"/DvdMenus/Sessions/{sid}/Input", {"Button": n}, **dev)

    def streams(item_id):
        it = call("GET", f"/Items/{item_id}?userId={uid}&fields=MediaStreams", token=token)
        return {s["Index"]: s for s in it.get("MediaStreams") or []}

    cid = cx["Id"]
    extras = wait_extras(token, uid, cid, 3)
    check("complex disc: 3 extras (two chained titles and the 16:9 title)", len(extras) == 3, json.dumps([e.get("Name") for e in extras]))
    main = streams(cid)
    langs = sorted((s["Type"], (s.get("Language") or "")[:2]) for s in main.values() if s["Type"] in ("Audio", "Subtitle"))
    check("complex MKV keeps 2 audio + 2 subtitle tracks with languages", langs == [("Audio", "en"), ("Audio", "fr"), ("Subtitle", "en"), ("Subtitle", "fr")], str(langs))
    chapters = call("GET", f"/Items/{cid}?userId={uid}&fields=Chapters", token=token).get("Chapters") or []
    check("complex MKV (joined around its still cell) has all 6 chapters", len(chapters) == 6, str(len(chapters)))

    st = call("POST", "/DvdMenus/Sessions", {"ItemId": cid, "Client": "tv", "MenuLang": "en", "AudioLang": "en", "SubLang": "en"}, **dev)
    sid = st["SessionId"]
    st = held(st, sid)
    check("complex: the grid title menu with 6 buttons", st["Mode"] == "menu" and len(st["Menu"]["Buttons"]) == 6, json.dumps(st)[:300])
    st = call("POST", f"/DvdMenus/Sessions/{sid}/Input", {"Key": "right"}, **dev)
    st = call("POST", f"/DvdMenus/Sessions/{sid}/Input", {"Key": "down"}, **dev)
    check("complex: right then down in the grid -> button 5", st["Menu"]["Highlighted"] == 5, str(st["Menu"]["Highlighted"]))
    # subtitles: French on
    st = held(press(sid, 6), sid)
    st = held(press(sid, 3), sid)
    st = press(sid, 1)
    ok = st["Mode"] == "play" and st["Play"]["ItemId"] == cid.replace("-", "")
    sub = main.get(st["Play"]["SubtitleStreamIndex"]) if ok else None
    check("complex: disc subtitle menu 'French' -> the MKV's French subtitle stream", bool(sub) and sub["Type"] == "Subtitle" and (sub.get("Language") or "").startswith("fr"),
          json.dumps(st.get("Play"))[:300] + " " + json.dumps(sub)[:200])
    st = call("POST", f"/DvdMenus/Sessions/{sid}/Sync", {"Event": "stopped", "ItemId": cid, "PositionTicks": 10_000_000}, **dev)
    st = held(st if st["Mode"] == "menu" else call("GET", f"/DvdMenus/Sessions/{sid}?since=0", **dev), sid)
    # setup: audio 2 (French)
    st = held(press(sid, 4), sid)
    st = held(press(sid, 2), sid)
    st = press(sid, 1)
    aud = main.get(st["Play"]["AudioStreamIndex"]) if st["Mode"] == "play" else None
    check("complex: disc setup 'audio 2' -> the MKV's French audio stream", bool(aud) and aud["Type"] == "Audio" and (aud.get("Language") or "").startswith("fr"),
          json.dumps(st.get("Play"))[:300])
    call("DELETE", f"/DvdMenus/Sessions/{sid}", **dev)

    # 16:9 title set, chained titles
    st = call("POST", "/DvdMenus/Sessions", {"ItemId": cid, "Client": "tv"}, **dev)
    sid = st["SessionId"]
    st = held(st, sid)
    st = held(press(sid, 5), sid)
    check("complex: the 16:9 title set's menu", st["Mode"] == "menu" and st["Menu"]["Aspect"] == "16:9" and len(st["Menu"]["Buttons"]) == 2, json.dumps(st.get("Menu"))[:300])
    st = press(sid, 1)
    ids = {e["Id"].replace("-", "") for e in extras}
    check("complex: its title is one of the extras", st["Mode"] == "play" and st["Play"]["ItemId"] in ids, json.dumps(st)[:200])
    st = call("POST", f"/DvdMenus/Sessions/{sid}/Sync", {"Event": "ended", "ItemId": st["Play"]["ItemId"]}, **dev)
    check("complex: after the 16:9 title the disc calls the top menu", st["Mode"] == "menu" and len(st["Menu"]["Buttons"]) == 6, st["Mode"])
    st = press(sid, 4)
    first = st["Play"]["ItemId"] if st["Mode"] == "play" else None
    st = call("POST", f"/DvdMenus/Sessions/{sid}/Sync", {"Event": "ended", "ItemId": first}, **dev)
    check("complex: chained title plays the next extra", st["Mode"] == "play" and st["Play"]["ItemId"] in ids and st["Play"]["ItemId"] != first, json.dumps(st)[:200])
    call("DELETE", f"/DvdMenus/Sessions/{sid}", **dev)

    # PAL, German menu and audio
    pid = pal["Id"]
    st = call("POST", "/DvdMenus/Sessions", {"ItemId": pid, "Client": "tv", "MenuLang": "de", "AudioLang": "de"}, **dev)
    sid = st["SessionId"]
    st = held(st, sid)
    check("PAL: German menu (4 buttons) at 720x576", st["Mode"] == "menu" and len(st["Menu"]["Buttons"]) == 4 and st["Menu"]["FrameHeight"] == 576, json.dumps(st.get("Menu"))[:300])
    st = press(sid, 1)
    aud = streams(pid).get(st["Play"]["AudioStreamIndex"]) if st["Mode"] == "play" else None
    check("PAL: preferred German audio", bool(aud) and (aud.get("Language") or "") in ("de", "ger", "deu"), json.dumps(aud)[:200])
    call("DELETE", f"/DvdMenus/Sessions/{sid}", **dev)


def main():
    wait_up()
    setup()
    token, uid = login(USER, PASSWORD, "ci-api")
    tv_token, _ = login(USER, PASSWORD, "ci-tv")

    # library
    call("POST", "/Library/VirtualFolders?name=Movies&collectionType=movies&refreshLibrary=false",
         {"LibraryOptions": {"PathInfos": [{"Path": "/media/movies"}], "EnableRealtimeMonitor": False}}, token=token)
    call("POST", "/Library/Refresh", token=token)
    movie = broken = extra = complex_ = pal = None
    for _ in range(120):
        items = call("GET", f"/Items?userId={uid}&recursive=true&includeItemTypes=Movie&fields=Path,MediaStreams", token=token)["Items"]
        movie = next((i for i in items if i.get("Path", "").endswith("Test Disc (2026).mkv")), None)
        broken = next((i for i in items if i.get("Path", "").endswith("Broken Disc (2026).mkv")), None)
        complex_ = next((i for i in items if i.get("Path", "").endswith("Disc complex (2026).mkv")), None)
        pal = next((i for i in items if i.get("Path", "").endswith("Disc pal (2026).mkv")), None)
        if movie and broken and complex_ and pal:
            break
        time.sleep(2)
    check("library scan found the complex and PAL discs", bool(complex_ and pal))
    check("library scan found both movies", bool(movie and broken))
    if not (movie and broken):
        return
    check("the library scan finished", wait_scan(token))
    mid = movie["Id"]
    extras = wait_extras(token, uid, mid, 1)
    extra = next((e for e in extras if "Disc title 02" in (e.get("Name") or "") or "Disc title 02" in (e.get("Path") or "")), None)
    check("the extra is a special feature of the movie", extra is not None, json.dumps(extras)[:300])

    # normal playback, plugin on (baseline taken with the plugin on, compared again with it off at the end)
    def playback_fingerprint(item_id):
        info = call("POST", f"/Items/{item_id}/PlaybackInfo?userId={uid}", {"UserId": uid, "MaxStreamingBitrate": 120000000}, token=token)
        srcs = [{k: v for k, v in s.items() if k not in ("TranscodingUrl", "LiveStreamId")} for s in info["MediaSources"]]
        status, _, raw = request("GET", f"/Videos/{item_id}/stream.mkv?static=true&ApiKey={token}", headers={"Range": "bytes=0-1048575"}, auth=False)
        return json.dumps(srcs, sort_keys=True), status, hashlib.sha256(raw).hexdigest()

    on_print = playback_fingerprint(mid)
    check("the MKV streams (plugin on)", on_print[1] in (200, 206), str(on_print[1]))

    # web injection
    _, _, html = request("GET", "/web/index.html", auth=False)
    injected = b"/DvdMenus/web/dvdmenus.js" in html
    check("jellyfin-web loads the disc menu script (File Transformation)", injected)
    s, h, js = request("GET", "/DvdMenus/web/dvdmenus.js", auth=False)
    check("the script is served without login", s == 200 and b"DvdMenus" in js and "javascript" in h.get("Content-Type", ""))

    # auth
    for method, path in [("GET", f"/DvdMenus/Items/{mid}"), ("POST", "/DvdMenus/Sessions"), ("GET", "/DvdMenus/Discs"),
                         ("GET", f"/DvdMenus/Assets/{mid}/manifest.json"), ("GET", "/DvdMenus/UserSettings")]:
        s, _, _ = request(method, path, {"ItemId": mid} if method == "POST" else None, auth=False)
        check(f"{method} {path.split('/')[2]} needs a session", s == 401, str(s))

    info = call("GET", f"/DvdMenus/Items/{mid}", token=token)
    check("the movie has a disc menu", info["HasMenu"] is True, json.dumps(info))
    binfo = call("GET", f"/DvdMenus/Items/{broken['Id']}", token=token)
    check("the hostile sidecar is ignored", binfo["HasMenu"] is False, json.dumps(binfo))
    discs = call("GET", "/DvdMenus/Discs", token=token)
    check("admin page lists the good disc as OK", any(d["Ok"] and d["Name"].startswith("Test Disc") for d in discs["Discs"]), json.dumps(discs)[:400])
    check("admin page shows why the hostile disc was rejected", any(not d["Ok"] and d["Error"] for d in discs["Discs"]), json.dumps(discs)[:400])
    check("helper is available and sandboxed", discs["Helper"].startswith("ready") and discs["Sandbox"], f'{discs["Helper"]} {discs["Sandbox"]}')
    print("helper:", discs["Helper"], "| web:", discs["WebInjection"])

    # a user who can't see the movie
    call("POST", "/Users/New", {"Name": OTHER, "Password": OTHER_PASSWORD}, token=token)
    other = call("GET", "/Users", token=token)
    oid = next(u["Id"] for u in other if u["Name"] == OTHER)
    pol = call("GET", f"/Users/{oid}", token=token)["Policy"]
    pol.update({"EnableAllFolders": False, "EnabledFolders": []})
    call("POST", f"/Users/{oid}/Policy", pol, token=token)
    otoken, _ = login(OTHER, OTHER_PASSWORD, "ci-other")

    # sessions (TV client: the app plays the title itself, so no Jellyfin remote control is needed)
    st = call("POST", "/DvdMenus/Sessions", {"ItemId": mid, "Client": "tv", "MenuLang": "en"}, token=tv_token, device="ci-tv")
    sid = st["SessionId"]
    check("a disc session opens (helper runs in the stock 12.4 container)", st["Mode"] == "menu", json.dumps(st)[:400])

    for method, path, body in [("GET", f"/DvdMenus/Items/{mid}", None), ("POST", "/DvdMenus/Sessions", {"ItemId": mid, "Client": "tv"}),
                               ("GET", f"/DvdMenus/Sessions/{sid}", None), ("POST", f"/DvdMenus/Sessions/{sid}/Input", {"Key": "down"}),
                               ("GET", f"/DvdMenus/Assets/{mid}/manifest.json", None)]:
        s, _, _ = request(method, path, body, token=otoken, device="ci-other")
        check(f"other user: {method} {path.split('/')[2]} is 404", s == 404, str(s))
    s, _, _ = request("GET", f"/DvdMenus/Sessions/{sid}", token=token, device="ci-api")
    check("a session is bound to its device", s == 404, str(s))
    s, _, _ = request("GET", "/DvdMenus/Discs", token=otoken, device="ci-other")
    check("admin endpoint needs an administrator", s == 403, str(s))

    def wait_state(pred, since=-1, tries=20):
        nonlocal st
        for _ in range(tries):
            st = call("GET", f"/DvdMenus/Sessions/{sid}?since={since}&wait=2", token=tv_token, device="ci-tv")
            if pred(st):
                return True
            since = st["Version"]
        return False

    # the warning clip, then the root menu
    m = st["Menu"]
    while st["Mode"] == "menu" and not st["Menu"]["Buttons"]:
        m = st["Menu"]
        if m["Still"] >= 0:
            st = call("POST", f"/DvdMenus/Sessions/{sid}/Input", {"StillDone": True}, token=tv_token, device="ci-tv")
        else:
            st = call("POST", f"/DvdMenus/Sessions/{sid}/Sync", {"Event": "tick", "ClipTime": m["NextSync"] or m["ClipDuration"]}, token=tv_token, device="ci-tv")
    m = st["Menu"]
    check("root menu with 4 buttons and highlights", len(m["Buttons"]) == 4 and all(b["Select"] for b in m["Buttons"]), json.dumps(m)[:500])

    # assets
    clip = m["H264"]
    s, h, body = request("GET", "/" + clip, token=tv_token, device="ci-tv", headers={"Range": "bytes=0-99"})
    check("menu clip: range request -> 206 with 100 bytes", s == 206 and len(body) == 100 and body[4:8] == b"ftyp", f"{s} {len(body)}")
    # a <video> element can't send headers: the web player authenticates media URLs with ?ApiKey= (what 12.4 accepts)
    s, _, body = request("GET", "/" + clip + "?ApiKey=" + tv_token, auth=False, headers={"Range": "bytes=0-99"})
    check("menu clip loads with only ?ApiKey= (as the browser's <video> asks)", s == 206 and len(body) == 100, str(s))
    etag = h.get("ETag")
    s, _, _ = request("GET", "/" + clip, token=tv_token, device="ci-tv", headers={"If-None-Match": etag or "x"})
    check("menu clip: ETag revalidation -> 304", s == 304, str(s))
    s, _, png = request("GET", "/" + m["Buttons"][0]["Select"], token=tv_token, device="ci-tv")
    check("highlight PNG served", s == 200 and png[:8] == b"\x89PNG\r\n\x1a\n", str(s))
    for bad in ["manifest.json", "ifo/VIDEO_TS.IFO", "../Test Disc (2026).mkv", "clips/h/..%2F..%2Fmanifest.json", "%2e%2e/x"]:
        s, _, _ = request("GET", f"/DvdMenus/Assets/{mid}/{urllib.parse.quote(bad, safe='/%')}", token=tv_token, device="ci-tv")
        check(f"asset {bad!r} is not served", s in (400, 404), str(s))

    # navigation + play hand-off + end of title back to the menu
    st = call("POST", f"/DvdMenus/Sessions/{sid}/Input", {"Key": "down"}, token=tv_token, device="ci-tv")
    check("down arrow moves the highlight", st["Menu"]["Highlighted"] == 2, str(st["Menu"]["Highlighted"]))
    st = call("POST", f"/DvdMenus/Sessions/{sid}/Input", {"Button": 1}, token=tv_token, device="ci-tv")
    check("Play button -> play the movie item", st["Mode"] == "play" and st["Play"]["ItemId"] == mid.replace("-", ""), json.dumps(st)[:300])
    st = call("POST", f"/DvdMenus/Sessions/{sid}/Sync", {"Event": "ended", "ItemId": mid}, token=tv_token, device="ci-tv")
    if st["Mode"] != "menu":
        wait_state(lambda x: x["Mode"] == "menu", st["Version"])
    check("end of the movie -> back to the disc menu", st["Mode"] == "menu", st["Mode"])
    # the disc's end command calls its chapter menu (Scenes); Menu -> root, then Extras
    check("the disc's own end command shows the Scenes menu", st["Menu"]["ClipId"] == "vtsm-1-1-2", st["Menu"]["ClipId"])
    st = call("POST", f"/DvdMenus/Sessions/{sid}/Input", {"Menu": "root"}, token=tv_token, device="ci-tv")
    check("Menu key -> root menu", st["Menu"]["ClipId"] == "vtsm-1-1-1", st["Menu"]["ClipId"])
    st = call("POST", f"/DvdMenus/Sessions/{sid}/Input", {"Button": 4}, token=tv_token, device="ci-tv")
    if extra:
        check("Extras button -> the extra's library item", st["Mode"] == "play" and st["Play"]["ItemId"] == extra["Id"].replace("-", ""), json.dumps(st)[:300])

    # user settings round trip
    call("POST", "/DvdMenus/UserSettings", {"DefaultToMenu": True, "SkipWarnings": False}, token=token)
    check("user setting saved", call("GET", "/DvdMenus/UserSettings", token=token)["DefaultToMenu"] is True)
    check("item reports the user's default", call("GET", f"/DvdMenus/Items/{mid}", token=token)["DefaultToMenu"] is True)

    # a killed helper ends only its session
    killed = kill_helpers()
    check("found the helper process to kill", killed >= 1, str(killed))
    s, _, raw = request("POST", f"/DvdMenus/Sessions/{sid}/Input", {"Key": "up"}, token=tv_token, device="ci-tv")
    ok = s == 404 or (s == 200 and json.loads(raw)["Mode"] in ("error", "play"))
    check("after the kill the session ends or reports an error", ok, f"{s} {raw[:200]!r}")
    s, _, _ = request("GET", "/System/Info", token=token)
    check("Jellyfin still answers after the helper died", s == 200, str(s))
    st2 = call("POST", "/DvdMenus/Sessions", {"ItemId": mid, "Client": "tv"}, token=tv_token, device="ci-tv")
    check("a new session works after the crash", st2["Mode"] == "menu", st2["Mode"])
    call("DELETE", f"/DvdMenus/Sessions/{st2['SessionId']}", token=tv_token, device="ci-tv")

    if complex_ and pal:
        complex_checks(token, tv_token, uid, complex_, pal)

    # hostile sidecar: its MKV still streams
    b_print = playback_fingerprint(broken["Id"])
    check("the movie with a hostile sidecar still streams", b_print[1] in (200, 206), str(b_print[1]))

    # plugin off: identical normal playback
    plugin_config(token, Enabled=False)
    off_print = playback_fingerprint(mid)
    check("PlaybackInfo identical with the plugin on and off", on_print[0] == off_print[0], f"\n{on_print[0][:400]}\n{off_print[0][:400]}")
    check("stream bytes identical with the plugin on and off", on_print[2] == off_print[2])
    check("plugin off: no disc menu", call("GET", f"/DvdMenus/Items/{mid}", token=token)["HasMenu"] is False)
    plugin_config(token, Enabled=True)
    call("POST", "/DvdMenus/UserSettings", {"DefaultToMenu": False, "SkipWarnings": False}, token=token)

    with open(os.path.join(HERE, "state.json"), "w", encoding="utf-8") as f:
        json.dump({"base": BASE, "user": USER, "password": PASSWORD, "movie": mid, "extra": extra and extra["Id"],
                   "complex": complex_ and complex_["Id"],
                   "injected": injected}, f)


if __name__ == "__main__":
    try:
        main()
    except Exception as e:  # noqa: BLE001 - report and fail
        check("integration run", False, repr(e))
    print(f"\n{len(failures)} failure(s)" if failures else "\nall passed")
    sys.exit(1 if failures else 0)
