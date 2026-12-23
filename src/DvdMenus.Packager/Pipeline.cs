// SPDX-License-Identifier: GPL-2.0-or-later
// convert: VIDEO_TS/ISO -> "<Name>/<Name>.mkv" + "<Name>.dvdmenu" + "extras/*.mkv", staged and moved into place atomically.
// Every step leaves a checkpoint in the work folder, so a rerun continues where it stopped.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DvdMenus.Format.Host;
using DvdMenus.Format.Ifo;
using DvdMenus.Format.Sidecar;

namespace DvdMenus.Packager;

public sealed class PackagerOptions
{
    public required string Source { get; init; }
    public required string Library { get; init; }
    public required string Name { get; init; }
    public string Work { get; init; } = Environment.GetEnvironmentVariable("DVDPKG_WORK") ?? "/work";
    public bool DryRun { get; init; }
    public bool Force { get; init; }
    public bool Hevc { get; init; }
    public int HevcQuality { get; init; } = 22;
    public bool Mpeg2Clips { get; init; } = true;
    public bool AllowMapDrift { get; init; }
    public bool KeepWork { get; init; }
    public string? HostPath { get; init; } = Environment.GetEnvironmentVariable("DVDNAV_HOST") ?? "/usr/local/bin/dvdnav-host";
    public bool HostSandbox { get; init; } = Environment.GetEnvironmentVariable("DVDNAV_HOST_NO_SANDBOX") != "1";
    public string? JellyfinUrl { get; init; } = Environment.GetEnvironmentVariable("JELLYFIN_URL");
    public string? JellyfinApiKey { get; init; } = Environment.GetEnvironmentVariable("JELLYFIN_API_KEY");
    /// <summary>Titles shorter than this are left out (filler cells, black padding).</summary>
    public long MinTitle90k { get; init; } = 90000;
}

public sealed record PlannedTitle(int Ttn, int Vts, int VtsTtn, string Kind, long Duration, string File);

public sealed record Plan(string DiscId, string Name, IReadOnlyList<PlannedTitle> Titles, IReadOnlyList<MenuPgc> Menus, bool Explored,
    IReadOnlyList<string> Notes);

public sealed class Pipeline
{
    public const string Version = "1.0.0";
    private readonly PackagerOptions _o;
    private readonly Tools _tools;
    private readonly Action<string> _log;

    public Pipeline(PackagerOptions o, Tools tools, Action<string> log)
    {
        _o = o;
        _tools = tools;
        _log = log;
    }

    public static string SafeName(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.Trim())
            sb.Append(char.IsLetterOrDigit(c) || c is ' ' or '(' or ')' or '-' or '_' or '.' or ',' or '\'' or '&' or '!' ? c : '_');
        var s = sb.ToString().Trim().TrimStart('.');
        while (s.Contains("..", StringComparison.Ordinal)) s = s.Replace("..", ".", StringComparison.Ordinal);
        if (s.Length > 120) s = s[..120].Trim();
        return s.Length == 0 ? "DVD" : s;
    }

    private bool HostAvailable => _o.HostPath is not null && File.Exists(_o.HostPath);

    private HostOptions HostOpts => new() { HostPath = _o.HostPath!, Sandbox = _o.HostSandbox, RequestTimeout = TimeSpan.FromSeconds(10) };

    // ------------------------------------------------------------------ plan

    public Plan MakePlan(DvdSource src, string navSidecar)
    {
        var notes = new List<string>();
        var vmg = IfoFile.Parse(src.ReadAll("VIDEO_TS.IFO")) as VmgIfo ?? throw new SourceException("VIDEO_TS.IFO is not a VMG");
        var vtss = new Dictionary<int, VtsIfo>();
        for (var v = 1; v <= vmg.TitleSetCount; v++)
        {
            var f = $"VTS_{v:00}_0.IFO";
            if (!src.Has(f)) { notes.Add($"{f} missing"); continue; }
            vtss[v] = IfoFile.Parse(src.ReadAll(f)) as VtsIfo ?? throw new SourceException($"{f} is not a VTS");
        }
        var reached = new Dictionary<int, ReachedTitle>();
        var explored = false;
        if (HostAvailable)
        {
            var ex = new Explorer(() => HostClient.StartSidecar(HostOpts, navSidecar)).Run();
            explored = true;
            foreach (var t in ex.Titles) reached[t.Ttn] = t;
            notes.AddRange(ex.Problems.Take(20).Select(p => "explore: " + p));
            if (ex.Truncated) notes.Add($"exploration stopped after {ex.Runs} runs; unreached titles may be missing");
            _log($"explored {ex.Runs} paths, {ex.Titles.Count} titles reachable");
        }
        else
        {
            notes.Add("dvdnav-host not available: every title is included (no reachability check)");
            foreach (var t in vmg.Titles) reached[t.Number] = new ReachedTitle(t.Number, t.TitleSet, false, Array.Empty<string>());
        }
        var rows = new List<(int Ttn, int Vts, int VtsTtn, long Dur, bool Early)>();
        foreach (var r in reached.Values)
        {
            if (r.Ttn < 1 || r.Ttn > vmg.Titles.Count) continue;
            var ti = vmg.Titles[r.Ttn - 1];
            if (!vtss.TryGetValue(ti.TitleSet, out var vts)) continue;
            long dur;
            try { dur = TitleMapper.Map(vts, ti.VtsTitle).Duration; }
            catch (MapException e) { notes.Add($"title {r.Ttn}: {e.Message}"); continue; }
            if (dur < _o.MinTitle90k) { notes.Add($"title {r.Ttn} skipped ({dur / 90000.0:0.0} s)"); continue; }
            rows.Add((r.Ttn, ti.TitleSet, ti.VtsTitle, dur, r.BeforeAnyButton));
        }
        if (rows.Count == 0) throw new SourceException("no playable titles found");
        var main = rows.MaxBy(r => r.Dur).Ttn;
        var name = SafeName(_o.Name);
        var titles = rows.OrderBy(r => r.Ttn).Select(r =>
        {
            var kind = r.Ttn == main ? "main" : r.Early && r.Dur < 180 * 90000L ? "warning" : "extra";
            var file = kind == "main" ? $"{name}.mkv" : kind == "warning" ? $"extras/Disc intro {r.Ttn:00}.mkv" : $"extras/Disc title {r.Ttn:00}.mkv";
            return new PlannedTitle(r.Ttn, r.Vts, r.VtsTtn, kind, r.Dur, file);
        }).ToList();
        var menus = MenuExtractor.MenuPgcs(vmg, 0).ToList();
        foreach (var (v, vts) in vtss) menus.AddRange(MenuExtractor.MenuPgcs(vts, v));
        return new Plan(src.DiscId(), name, titles, menus, explored, notes);
    }

    // ------------------------------------------------------------------ nav sidecar (IFOs, menu VOBs, skeletons)

    public static void WriteNavEntries(DvdSource src, SidecarWriter w, Action<string>? log = null)
    {
        foreach (var f in src.Files)
        {
            if (f.EndsWith(".IFO", StringComparison.Ordinal) || f.EndsWith(".BUP", StringComparison.Ordinal))
                w.Add("ifo/" + f, src.ReadAll(f));
            else if (f == "VIDEO_TS.VOB" || f.EndsWith("_0.VOB", StringComparison.Ordinal))
            {
                using var s = src.Open(f);
                w.Add("vob/" + f, s);
            }
            else if (f.EndsWith(".VOB", StringComparison.Ordinal))
            {
                using var s = src.Open(f);
                var ms = new MemoryStream();
                var n = Skeleton.Write(s, src.Length(f), ms);
                ms.Position = 0;
                w.Add("skel/" + f[..^4] + ".SKL", ms);
                log?.Invoke($"skeleton {f}: {n} NAV packs");
            }
        }
    }

    // ------------------------------------------------------------------ convert

    /// <summary>The disc packaged in a movie folder, or null when there is none (or its .dvdmenu is broken).</summary>
    internal static string? PackagedDisc(string library, string name)
    {
        var sidecar = Path.Combine(library, name, name + ".dvdmenu");
        if (!File.Exists(sidecar)) return null;
        try
        {
            using var a = SidecarArchive.Open(sidecar);
            return Manifest.Parse(a.ReadAll("manifest.json"), a).DiscId;
        }
        catch (SidecarFormatException) { return ""; }
    }

    /// <summary>
    /// The name to package a disc under when nobody is there to choose one: box sets and seasons give every disc the same
    /// title, so the second one becomes "Show (2005) - Disc 2". A disc that is already there keeps its name.
    /// </summary>
    public static string FreeName(string library, string name, string discId)
    {
        name = SafeName(name);
        if (name.Length > 100) name = name[..100].Trim(); // room for the suffix within SafeName's limit
        for (var n = 1; n <= 99; n++)
        {
            var candidate = n == 1 ? name : SafeName($"{name} - Disc {n}");
            if (PackagedDisc(library, candidate) is not { } id || id == discId) return candidate;
        }
        throw new ToolException($"99 discs are already called \"{name}\"");
    }

    /// <summary>What the movie folder already has that this disc would overwrite.</summary>
    internal static IReadOnlyList<string> Conflicts(string target, IEnumerable<string> files) =>
        files.Select(f => Path.Combine(target, f)).Where(File.Exists).ToList();

    /// <summary>Bytes that must be free: the titles once more (MKV), plus the menus.</summary>
    internal static long SpaceNeeded(DvdSource src) => src.Files.Sum(src.Length) / 20 * 21 + 64L * 1024 * 1024;

    private static long? FreeSpace(string folder)
    {
        try { return new DriveInfo(Path.GetFullPath(folder)).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>Everything that would only fail after hours of work is checked first.</summary>
    private void Preflight(DvdSource src, Plan plan, string target, string work)
    {
        if (!Directory.Exists(_o.Library)) throw new ToolException($"the library folder {_o.Library} does not exist");
        if (!_o.Force)
        {
            var there = Conflicts(target, plan.Titles.Select(t => t.File).Append(plan.Name + ".dvdmenu"));
            if (there.Count > 0) throw new ToolException($"already in the library: {string.Join(", ", there)}; use --force to replace");
        }
        var need = SpaceNeeded(src);
        // finished titles in the work folder were paid for by an earlier run
        var have = Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
        if (FreeSpace(work) is long w && w + have < need)
            throw new ToolException($"not enough space in {_o.Work}: {w >> 20} MB free, about {need >> 20} MB needed");
        if (FreeSpace(_o.Library) is long l && l + have < need)
            throw new ToolException($"not enough space in {_o.Library}: {l >> 20} MB free, about {need >> 20} MB needed");
    }

    private string OptionsHash() => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
        $"{Version}|{_o.Hevc}|{_o.HevcQuality}|{_o.Mpeg2Clips}|{_o.MinTitle90k}")))[..16];

    public async Task<int> ConvertAsync(CancellationToken ct)
    {
        using var src = DvdSource.FromPath(_o.Source);
        var discId = src.DiscId();
        var name = SafeName(_o.Name);
        var target = Path.Combine(_o.Library, name);
        var targetSidecar = Path.Combine(target, name + ".dvdmenu");
        if (File.Exists(targetSidecar) && !_o.Force)
        {
            try
            {
                using var a = SidecarArchive.Open(targetSidecar);
                if (Manifest.Parse(a.ReadAll("manifest.json"), a).DiscId == discId)
                {
                    _log($"already packaged: {targetSidecar} (use --force to redo)");
                    return 0;
                }
            }
            catch (SidecarFormatException) { }
            throw new ToolException($"{targetSidecar} exists for a different disc; use --force to replace it");
        }

        var work = Path.Combine(_o.Work, discId[..16] + "-" + OptionsHash());
        Directory.CreateDirectory(work);
        var nav = Path.Combine(work, "nav.dvdmenu");
        if (!File.Exists(nav + ".ok"))
        {
            using (var w = SidecarWriter.Create(nav)) WriteNavEntries(src, w, _log);
            File.WriteAllText(nav + ".ok", discId);
        }
        var plan = MakePlan(src, nav);
        PrintPlan(plan);
        if (_o.DryRun) return 0;
        Preflight(src, plan, target, work);
        if (!await _tools.HasDvdVideoAsync(ct)) throw new ToolException($"{_tools.Ffmpeg} has no dvdvideo demuxer (needs libdvdnav)");

        var vmg = (VmgIfo)IfoFile.Parse(src.ReadAll("VIDEO_TS.IFO"));
        var vtss = new Dictionary<int, VtsIfo>();
        foreach (var t in plan.Titles)
            if (!vtss.ContainsKey(t.Vts)) vtss[t.Vts] = (VtsIfo)IfoFile.Parse(src.ReadAll($"VTS_{t.Vts:00}_0.IFO"));
        // a disc is PAL or NTSC throughout; the VMG's menu attributes are meaningless when it has no menus
        var discVideo = vtss.Count > 0 ? vtss[vtss.Keys.Min()].Video : vmg.MenuVideo;
        var pal = discVideo.Standard == VideoStandard.Pal;

        // titles
        var mtitles = new List<ManifestTitle>();
        Directory.CreateDirectory(Path.Combine(work, "titles"));
        foreach (var t in plan.Titles)
        {
            var vts = vtss[t.Vts];
            var (cells, chapters, dur) = TitleMapper.Map(vts, t.VtsTtn);
            var outFile = Path.Combine(work, "titles", $"t{t.Ttn:00}.mkv");
            var mapFile = outFile + ".streams.json";
            if (!File.Exists(outFile + ".ok"))
            {
                _log($"title {t.Ttn} ({t.Kind}, {dur / 90000.0 / 60:0.0} min): remux");
                var srcProbe = await _tools.ProbeAsync(Tools.DvdInput(src.DiscPath, title: t.Ttn), ct);
                var tmp = outFile + ".tmp.mkv";
                var segments = TitleMapper.Segments(vts, t.VtsTtn);
                if (segments.Count == 1)
                    await _tools.RunAsync(_tools.Ffmpeg, Tools.TitleRemux(src.DiscPath, t.Ttn, tmp), ct);
                else
                    await RemuxInPiecesAsync(src, t.Ttn, segments, chapters, dur, pal, tmp, ct);
                if (_o.Hevc)
                {
                    _log($"title {t.Ttn}: HEVC (QSV)");
                    var hevc = outFile + ".hevc.mkv";
                    await _tools.RunAsync(_tools.JellyfinFfmpeg, Tools.HevcQsv(tmp, hevc, _o.HevcQuality), ct);
                    File.Move(hevc, tmp, true);
                }
                var probe = await _tools.ProbeAsync(new[] { "-i", tmp }, ct);
                var problems = TitleMapper.Verify(chapters, probe, dur, pal);
                if (problems.Count > 0)
                {
                    var msg = $"title {t.Ttn}: the MKV does not match the disc:\n  " + string.Join("\n  ", problems);
                    if (!_o.AllowMapDrift) throw new MapException(msg);
                    _log("WARNING " + msg);
                }
                var firstPgc = vts.TitlePgcs[TitleMapper.Pgcns(vts, t.VtsTtn)[0] - 1].Pgc;
                var (audio, subp) = TitleMapper.Streams(vts, firstPgc, srcProbe);
                File.WriteAllBytes(mapFile, JsonSerializer.SerializeToUtf8Bytes(new { audio, subp }, Manifest.Json));
                File.Move(tmp, outFile, true);
                File.WriteAllText(outFile + ".ok", "");
            }
            using var mj = JsonDocument.Parse(File.ReadAllBytes(mapFile));
            var audioL = mj.RootElement.GetProperty("audio").Deserialize<List<ManifestStream>>(Manifest.Json)!;
            var subpL = mj.RootElement.GetProperty("subp").Deserialize<List<ManifestStream>>(Manifest.Json)!;
            mtitles.Add(new ManifestTitle(t.Ttn, t.Vts, t.VtsTtn, t.File, t.Kind, dur, chapters, cells, audioL, subpL));
        }

        // menus
        var clips = new List<ManifestClip>();
        var overlays = new List<ManifestOverlay>();
        var files = new Dictionary<string, string>(StringComparer.Ordinal); // entry -> file on disk
        var clipDir = Path.Combine(work, "clips");
        Directory.CreateDirectory(clipDir);
        // overlay frame: the menus' own video attributes, from the VMG if it has menus, else the first title set
        var menuVideo = vmg.MenuUnits.Count > 0 || vtss.Count == 0 ? vmg.MenuVideo : vtss[vtss.Keys.Min()].MenuVideo;
        if (menuVideo.Standard != discVideo.Standard) menuVideo = discVideo; // attributes left empty by the authoring tool
        var frameW = menuVideo.Width;
        var frameH = menuVideo.Height;
        foreach (var m in plan.Menus)
        {
            var h264 = Path.Combine(clipDir, m.ClipId + ".mp4");
            var mpeg2 = Path.Combine(clipDir, m.ClipId + ".mpg");
            var ovl = Path.Combine(clipDir, m.ClipId + ".overlays");
            if (!File.Exists(h264 + ".ok"))
            {
                _log($"menu {m.ClipId}");
                var probe = await _tools.ProbeAsync(Tools.DvdInput(src.DiscPath, menu: (m.Lu, m.Vts, m.Entry.Number)), ct);
                if (!probe.Streams.Any(s => s.Type == "video"))
                {
                    _log($"menu {m.ClipId}: no video, skipped");
                    File.WriteAllText(h264 + ".skip", "");
                    File.WriteAllText(h264 + ".ok", "");
                    continue;
                }
                var starts = m.Cells.Select(c => c.Start).ToList();
                await _tools.RunAsync(_tools.Ffmpeg, Tools.MenuH264(src.DiscPath, m.Lu, m.Vts, m.Entry.Number, starts,
                    probe.Streams.Any(s => s.Type == "audio"), h264 + ".tmp"), ct);
                File.Move(h264 + ".tmp", h264, true);
                if (_o.Mpeg2Clips)
                {
                    await _tools.RunAsync(_tools.Ffmpeg, Tools.MenuMpeg2(src.DiscPath, m.Lu, m.Vts, m.Entry.Number, mpeg2 + ".tmp"), ct);
                    File.Move(mpeg2 + ".tmp", mpeg2, true);
                }
                var vobName = MenuExtractor.MenuVob(m.Vts);
                OverlayOutput o;
                using (var vob = src.Open(vobName)) o = MenuExtractor.Overlays(m, vob, src.Length(vobName), frameW, frameH);
                foreach (var n in o.Notes) _log("note: " + n);
                Directory.CreateDirectory(ovl);
                var index = new List<object>();
                var k = 0;
                foreach (var (entry, bytes) in o.Files)
                {
                    var f = Path.Combine(ovl, $"{k++:00000}.png");
                    File.WriteAllBytes(f, bytes);
                    index.Add(new { entry, file = Path.GetFileName(f) });
                }
                File.WriteAllBytes(Path.Combine(ovl, "overlays.json"), JsonSerializer.SerializeToUtf8Bytes(new { o.Overlays, index }, Manifest.Json));
                File.WriteAllText(h264 + ".ok", "");
            }
            if (File.Exists(h264 + ".skip")) continue;
            var h264Entry = $"clips/h/{m.ClipId}.mp4";
            string? mpgEntry = _o.Mpeg2Clips && File.Exists(mpeg2) ? $"clips/m/{m.ClipId}.mpg" : null;
            files[h264Entry] = h264;
            if (mpgEntry is not null) files[mpgEntry] = mpeg2;
            clips.Add(new ManifestClip(m.ClipId, m.Domain, m.Vts, m.Lang, m.Entry.Number, h264Entry, mpgEntry, m.Pgc.PlaybackTime.Ticks90k,
                m.Pgc.StillTime, m.Loops, m.Cells, m.Aspect));
            using var oj = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(ovl, "overlays.json")));
            overlays.AddRange(oj.RootElement.GetProperty("overlays").Deserialize<List<ManifestOverlay>>(Manifest.Json)!);
            foreach (var ix in oj.RootElement.GetProperty("index").EnumerateArray())
                files[ix.GetProperty("entry").GetString()!] = Path.Combine(ovl, ix.GetProperty("file").GetString()!);
        }

        var manifest = new Manifest(Manifest.CurrentVersion, Version, discId, pal ? "PAL" : "NTSC", frameW, frameH,
            clips.Select(c => c.Lang).Where(l => !string.IsNullOrEmpty(l)).Distinct().ToList(), mtitles, clips, overlays, null);
        // validate before anything is written to the library
        manifest.Validate(null);

        // staging on the library's filesystem, then one rename per file
        var staging = Path.Combine(_o.Library, ".dvd-packager-staging", discId[..16]);
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        var stagedMovie = Path.Combine(staging, name);
        Directory.CreateDirectory(Path.Combine(stagedMovie, "extras"));
        var stagedSidecar = Path.Combine(stagedMovie, name + ".dvdmenu");
        using (var w = SidecarWriter.Create(stagedSidecar))
        {
            using (var navA = SidecarArchive.Open(nav))
                foreach (var e in navA.Entries)
                {
                    using var s = navA.OpenRead(e.Name);
                    w.Add(e.Name, s);
                }
            foreach (var (entry, file) in files.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                using var s = File.OpenRead(file);
                w.Add(entry, s);
            }
            w.Add("manifest.json", manifest.ToJson());
        }
        using (var check = SidecarArchive.Open(stagedSidecar))
        {
            Manifest.Parse(check.ReadAll("manifest.json"), check);
            if (HostAvailable)
            {
                using var h = HostClient.StartSidecar(HostOpts, stagedSidecar);
                var r = h.Send("INIT");
                r = h.Send("RUN");
                if (r.Fatal || r.State is null || r.State.Phase == "error") throw new ToolException("dvdnav-host cannot run the new sidecar: " + (r.Error ?? r.State?.Error));
            }
        }
        foreach (var t in plan.Titles)
        {
            var from = Path.Combine(work, "titles", $"t{t.Ttn:00}.mkv");
            var to = Path.Combine(stagedMovie, t.File);
            MoveOrCopy(from, to);
            File.Delete(from + ".ok");
        }
        if (!Directory.EnumerateFileSystemEntries(Path.Combine(stagedMovie, "extras")).Any()) Directory.Delete(Path.Combine(stagedMovie, "extras"));

        Place(stagedMovie, target);
        Directory.Delete(staging, true);
        var stagingRoot = Path.Combine(_o.Library, ".dvd-packager-staging");
        if (Directory.Exists(stagingRoot) && !Directory.EnumerateFileSystemEntries(stagingRoot).Any()) Directory.Delete(stagingRoot);
        _log($"done: {target}");
        if (!_o.KeepWork) Directory.Delete(work, true);
        await NotifyJellyfinAsync(target, ct);
        return 0;
    }

    private static void MoveOrCopy(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        try { File.Move(from, to, true); }
        catch (IOException)
        {
            File.Copy(from, to + ".part", true);
            File.Move(to + ".part", to, true);
            File.Delete(from);
        }
    }

    /// <summary>Moves the staged folder into the library: one directory rename, or file renames into an existing folder.</summary>
    private void Place(string staged, string target)
    {
        if (!Directory.Exists(target))
        {
            Directory.Move(staged, target);
            return;
        }
        // movie folder exists (an earlier rip): the sidecar goes last, so a half-placed folder never advertises menus
        var all = Directory.EnumerateFiles(staged, "*", SearchOption.AllDirectories)
            .OrderBy(f => f.EndsWith(".dvdmenu", StringComparison.Ordinal) ? 1 : 0).ToList();
        // all or nothing: look before the first file is moved
        if (!_o.Force && Conflicts(target, all.Select(f => Path.GetRelativePath(staged, f))) is { Count: > 0 } there)
            throw new ToolException($"{string.Join(", ", there)} already exists; use --force to replace it");
        foreach (var f in all)
        {
            var rel = Path.GetRelativePath(staged, f);
            var to = Path.Combine(target, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(f, to, true);
        }
    }

    private async Task NotifyJellyfinAsync(string folder, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(_o.JellyfinUrl) || string.IsNullOrEmpty(_o.JellyfinApiKey)) return;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            using var req = new HttpRequestMessage(HttpMethod.Post, _o.JellyfinUrl.TrimEnd('/') + "/Library/Media/Updated");
            req.Headers.TryAddWithoutValidation("Authorization", $"MediaBrowser Token=\"{_o.JellyfinApiKey}\"");
            var body = JsonSerializer.Serialize(new { Updates = new[] { new { Path = folder, UpdateType = "Created" } } });
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var res = await http.SendAsync(req, ct);
            _log(res.IsSuccessStatusCode ? "Jellyfin scan requested" : $"Jellyfin scan request failed: {(int)res.StatusCode}");
        }
        catch (Exception e) when (e is not OutOfMemoryException) // the movie is in place already: a wrong URL must not fail it
        {
            _log("Jellyfin scan request failed: " + e.Message);
        }
    }

    public void PrintPlan(Plan p)
    {
        _log($"disc {p.DiscId[..16]} -> \"{p.Name}\" ({(p.Explored ? "titles found by walking the menus" : "all titles")})");
        foreach (var t in p.Titles)
            _log($"  title {t.Ttn,2} vts {t.Vts} ttn {t.VtsTtn}  {t.Duration / 90000.0 / 60,6:0.0} min  {t.Kind,-7}  -> {t.File}");
        _log($"  {p.Menus.Count} menu PGCs");
        foreach (var n in p.Notes) _log("  note: " + n);
    }

    /// <summary>A title with stills inside: each still-free chapter range on its own, checked, then joined.</summary>
    private async Task RemuxInPiecesAsync(DvdSource src, int ttn, IReadOnlyList<(int First, int Last)> segments,
        IReadOnlyList<ManifestChapter> chapters, long duration, bool pal, string output, CancellationToken ct)
    {
        _log($"title {ttn}: stills inside, remuxing {segments.Count} pieces ({string.Join(", ", segments.Select(x => $"ch {x.First}-{x.Last}"))})");
        var pieces = new List<string>();
        for (var i = 0; i < segments.Count; i++)
        {
            var (first, last) = segments[i];
            var piece = $"{output}.p{i + 1}.mkv";
            await _tools.RunAsync(_tools.Ffmpeg, Tools.TitleRemux(src.DiscPath, ttn, piece, (first, last)), ct);
            var expect = (last < chapters.Count ? chapters[last].MkvTime : duration) - chapters[first - 1].MkvTime;
            var probe = await _tools.ProbeAsync(new[] { "-i", piece }, ct);
            if (probe.Duration90k > 0 && Math.Abs(probe.Duration90k - expect) > 90000)
                throw new MapException($"title {ttn} chapters {first}-{last}: the piece lasts {probe.Duration90k / 90000.0:0.00} s, " +
                                       $"the disc {expect / 90000.0:0.00} s (a still in the middle of a chapter?)");
            pieces.Add(piece);
        }
        var list = output + ".concat.txt";
        var meta = output + ".chapters.txt";
        File.WriteAllText(list, Tools.ConcatList(pieces));
        File.WriteAllText(meta, TitleMapper.FfMetadata(chapters, duration));
        await _tools.RunAsync(_tools.Ffmpeg, Tools.JoinPieces(list, meta, output), ct);
        foreach (var f in pieces.Append(list).Append(meta)) File.Delete(f);
    }
}
