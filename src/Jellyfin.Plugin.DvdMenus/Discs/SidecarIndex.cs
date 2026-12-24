// SPDX-License-Identifier: GPL-2.0-or-later
// Finds and validates the .dvdmenu that belongs to a video item. On demand, cached by path + size + mtime.
// Paths come from Jellyfin's own item records, never from a request.
using System.Collections.Concurrent;
using DvdMenus.Format.Sidecar;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvdMenus.Discs;

public sealed record DiscInfo(string SidecarPath, string Folder, Manifest Manifest, ManifestTitle? Title, long Length, DateTime Modified,
    IReadOnlySet<string> Assets)
{
    /// <summary>The entries clients may load: clips and highlight images the manifest lists, nothing else in the zip.</summary>
    public static IReadOnlySet<string> AssetsOf(Manifest m)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? e) { if (e is not null) set.Add(e); }
        foreach (var c in m.Clips) { Add(c.H264); Add(c.Mpeg2); }
        foreach (var o in m.Overlays)
        {
            Add(o.Base);
            foreach (var b in o.Buttons) { Add(b.Select); Add(b.Action); }
        }
        return set;
    }
}

public sealed class SidecarIndex
{
    private readonly ILogger<SidecarIndex> _log;
    private readonly ConcurrentDictionary<string, (long Len, DateTime Mod, DiscInfo? Disc, string? Error)> _cache = new(StringComparer.Ordinal);

    public SidecarIndex(ILogger<SidecarIndex> log) => _log = log;

    public string? LastError(string sidecar) => _cache.TryGetValue(sidecar, out var c) ? c.Error : null;

    /// <summary>Candidate sidecars for a video file: "Movie.dvdmenu" next to it, or for files in extras/, the parent's.</summary>
    public static IEnumerable<string> Candidates(string videoPath)
    {
        var dir = Path.GetDirectoryName(videoPath);
        if (dir is null) yield break;
        yield return Path.ChangeExtension(videoPath, ".dvdmenu");
        if (Path.GetFileName(dir).Equals("extras", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(dir);
            foreach (var f in SidecarsIn(parent)) yield return f;
        }
    }

    private static List<string> SidecarsIn(string? folder)
    {
        try
        {
            return folder is not null && Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*.dvdmenu").Order(StringComparer.Ordinal).Take(4).ToList() : new List<string>();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new List<string>(); }
    }

    /// <summary>The disc for a video file, with the manifest title that is this file (null if none / invalid).</summary>
    public DiscInfo? ForVideo(string? videoPath)
    {
        if (string.IsNullOrEmpty(videoPath)) return null;
        foreach (var sc in Candidates(videoPath))
        {
            var d = Load(sc);
            if (d is null) continue;
            var rel = Path.GetRelativePath(d.Folder, videoPath).Replace('\\', '/');
            var t = d.Manifest.Titles.FirstOrDefault(x => string.Equals(x.File, rel, StringComparison.Ordinal));
            if (t is not null || sc == Path.ChangeExtension(videoPath, ".dvdmenu")) return d with { Title = t };
        }
        return null;
    }

    public DiscInfo? Load(string sidecar)
    {
        FileInfo fi;
        try
        {
            fi = new FileInfo(sidecar);
            if (!fi.Exists || fi.LinkTarget is not null) return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        if (_cache.TryGetValue(sidecar, out var c) && c.Len == fi.Length && c.Mod == fi.LastWriteTimeUtc) return c.Disc;
        DiscInfo? disc = null;
        string? error = null;
        var transient = false;
        try
        {
            using var a = SidecarArchive.Open(sidecar);
            var m = Manifest.Parse(a.ReadAll("manifest.json"), a);
            disc = new DiscInfo(sidecar, Path.GetDirectoryName(sidecar)!, m, null, fi.Length, fi.LastWriteTimeUtc, DiscInfo.AssetsOf(m));
        }
        catch (Exception e) when (e is SidecarFormatException or IOException)
        {
            error = e.Message;
            transient = e is not SidecarFormatException { Transient: false };
            _log.LogWarning("DVD Menus: ignoring {Sidecar}: {Error}", sidecar, e.Message);
        }
        if (_cache.Count > 2000) _cache.Clear();
        // a file that could not be read is looked at again next time (its size and date do not change when it is repaired)
        _cache[sidecar] = (transient ? -1 : fi.Length, fi.LastWriteTimeUtc, disc, error);
        return disc;
    }

    private readonly ConcurrentDictionary<string, (long Len, DateTime Mod, SidecarArchive Archive)> _open = new(StringComparer.Ordinal);

    /// <summary>A shared open archive for serving assets (read-only, thread-safe positional reads), reopened when the file changes.</summary>
    public SidecarArchive? Archive(DiscInfo d)
    {
        if (_open.TryGetValue(d.SidecarPath, out var o) && o.Len == d.Length && o.Mod == d.Modified) return o.Archive;
        try
        {
            var a = SidecarArchive.Open(d.SidecarPath);
            if (_open.Count > 64)
                foreach (var k in _open.Keys.Take(32).ToList())
                    _open.TryRemove(k, out _); // handles close when no request uses them any more
            _open[d.SidecarPath] = (d.Length, d.Modified, a);
            // the previous handle (if any) is left to the finalizer: a request may still be reading from it
            return a;
        }
        catch (SidecarFormatException) { return null; }
    }

    public IReadOnlyDictionary<string, string?> Known() => _cache.ToDictionary(k => k.Key, v => v.Value.Error);
}
