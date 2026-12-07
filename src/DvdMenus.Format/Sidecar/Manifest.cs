// SPDX-License-Identifier: GPL-2.0-or-later
// manifest.json of a .dvdmenu sidecar (formatVersion 1). See docs/FORMAT.md and docs/schema/dvdmenu-1.schema.json.
// All times are 90 kHz ticks (integers), all coordinates are in the disc's stored frame (720x480 or 720x576).
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DvdMenus.Format.Sidecar;

public sealed record ManifestChapter(int Ptt, int Pgcn, int Pgn, long MkvTime);

/// <summary>One cell of a title PGC and where it is in the MKV.</summary>
public sealed record ManifestCell(int Pgcn, int Cell, long DvdStart, long DvdDuration, long MkvStart);

public sealed record ManifestStream(int DvdStream, string Lang, int MkvOrder, bool Forced = false);

public sealed record ManifestTitle(
    int Ttn, int Vts, int VtsTtn, string File, string Kind, long Duration,
    IReadOnlyList<ManifestChapter> Chapters, IReadOnlyList<ManifestCell> Cells,
    IReadOnlyList<ManifestStream> Audio, IReadOnlyList<ManifestStream> Subpictures);

public sealed record ManifestClipCell(int Cell, long Start, long End, int Still);

/// <summary>A menu PGC rendered as a video. Domain "vmgm" (vts 0) or "vtsm".</summary>
public sealed record ManifestClip(
    string Id, string Domain, int Vts, string Lang, int Pgcn, string H264, string? Mpeg2, long Duration,
    int StillTime, bool Loop, IReadOnlyList<ManifestClipCell> Cells, string Aspect);

public sealed record ManifestButton(int N, int X0, int Y0, int X1, int Y1, string? Select, string? Action);

/// <summary>Highlight images for one HLI segment of one menu cell, in one display mode.</summary>
public sealed record ManifestOverlay(
    string Clip, int Cell, long HliStart, string Mode, string? Base, IReadOnlyList<ManifestButton> Buttons);

public sealed record Manifest(
    int FormatVersion, string Packager, string DiscId, string Standard, int FrameWidth, int FrameHeight,
    IReadOnlyList<string> MenuLanguages, IReadOnlyList<ManifestTitle> Titles, IReadOnlyList<ManifestClip> Clips,
    IReadOnlyList<ManifestOverlay> Overlays, string? DiscTitle = null)
{
    public const int CurrentVersion = 1;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 16,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

    /// <summary>Parses and validates a manifest. When an archive is given, every referenced entry must exist in it.</summary>
    public static Manifest Parse(ReadOnlySpan<byte> json, SidecarArchive? archive = null)
    {
        if (json.Length > SidecarLimits.Default.MaxManifestBytes) throw new SidecarFormatException("manifest too large");
        Manifest? m;
        try { m = JsonSerializer.Deserialize<Manifest>(json, Json); }
        catch (JsonException e) { throw new SidecarFormatException("manifest is not valid: " + e.Message); }
        if (m is null) throw new SidecarFormatException("empty manifest");
        try { m.Validate(archive); }
        catch (NullReferenceException) { throw new SidecarFormatException("manifest: missing required value"); }
        return m;
    }

    private static void Check(bool ok, string what)
    {
        if (!ok) throw new SidecarFormatException("manifest: " + what);
    }

    private static bool Lang(string s) => s.Length == 0 || (s.Length == 2 && char.IsAsciiLetterLower(s[0]) && char.IsAsciiLetterLower(s[1]));

    /// <summary>A file next to the movie: "Name.mkv" or "extras/Name.mkv"; no separators beyond that, no dot-dot.</summary>
    public static bool MediaFileOk(string f)
    {
        if (f.Length is 0 or > 200 || f.Contains("..", StringComparison.Ordinal) || f.Contains('\\') || f.StartsWith('/')) return false;
        var parts = f.Split('/');
        if (parts.Length > 2 || (parts.Length == 2 && parts[0] != "extras")) return false;
        var name = parts[^1];
        if (!name.EndsWith(".mkv", StringComparison.Ordinal)) return false;
        foreach (var c in name) if (char.IsControl(c) || c is ':' or '*' or '?' or '"' or '<' or '>' or '|') return false;
        return true;
    }

    public void Validate(SidecarArchive? archive)
    {
        Check(FormatVersion == CurrentVersion, $"unsupported formatVersion {FormatVersion}");
        Check(Standard is "NTSC" or "PAL", "standard");
        Check(FrameWidth is 720 or 704 or 352 && FrameHeight == (Standard == "PAL" ? 576 : 480), "frame size");
        Check(DiscId.Length is > 0 and <= 64 && DiscId.All(char.IsAsciiHexDigitLower), "discId");
        Check(Packager.Length <= 32, "packager");
        Check(DiscTitle is null || DiscTitle.Length <= 200, "discTitle");
        Check(MenuLanguages.Count <= 100 && MenuLanguages.All(Lang), "menuLanguages");
        Check(Titles.Count <= 99 && Clips.Count <= 5000 && Overlays.Count <= 50000, "counts");
        const long MaxTime = 90000L * 3600 * 24;
        bool T(long t) => t is >= 0 and <= MaxTime;
        bool Entry(string? e) => e is null || (SidecarArchive.NameOk(e) && (archive is null || archive.Get(e) is not null));
        foreach (var t in Titles)
        {
            Check(t.Ttn is >= 1 and <= 99 && t.Vts is >= 1 and <= 99 && t.VtsTtn is >= 1 and <= 99, "title numbers");
            Check(MediaFileOk(t.File), $"title file '{t.File}'");
            Check(t.Kind is "main" or "extra" or "warning", "title kind");
            Check(T(t.Duration), "title duration");
            Check(t.Chapters.Count <= 999 && t.Cells.Count <= 255 * 16, "title chapters/cells");
            Check(t.Chapters.All(c => c.Ptt is >= 1 and <= 999 && c.Pgcn is >= 1 and <= 999 && c.Pgn is >= 1 and <= 255 && T(c.MkvTime)), "chapter");
            Check(t.Cells.All(c => c.Pgcn is >= 1 and <= 999 && c.Cell is >= 1 and <= 255 && T(c.DvdStart) && T(c.DvdDuration) && T(c.MkvStart)), "cell");
            Check(t.Audio.Count <= 8 && t.Audio.All(s => s.DvdStream is >= 0 and < 8 && Lang(s.Lang) && s.MkvOrder is >= 0 and < 64), "audio");
            Check(t.Subpictures.Count <= 32 && t.Subpictures.All(s => s.DvdStream is >= 0 and < 32 && Lang(s.Lang) && s.MkvOrder is >= 0 and < 128), "subpictures");
        }
        var clipIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in Clips)
        {
            Check(c.Id.Length is > 0 and <= 64 && c.Id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'), "clip id");
            Check(clipIds.Add(c.Id), "duplicate clip id");
            Check(c.Domain is "vmgm" or "vtsm" && (c.Domain == "vmgm" ? c.Vts == 0 : c.Vts is >= 1 and <= 99), "clip domain");
            Check(Lang(c.Lang) && c.Pgcn is >= 1 and <= 999 && T(c.Duration) && c.StillTime is >= 0 and <= 255, "clip fields");
            Check(c.Aspect is "4:3" or "16:9", "clip aspect");
            Check(Entry(c.H264) && Entry(c.Mpeg2), "clip entries");
            Check(c.Cells.Count <= 255 && c.Cells.All(x => x.Cell is >= 1 and <= 255 && T(x.Start) && T(x.End) && x.End >= x.Start && x.Still is >= 0 and <= 255), "clip cells");
        }
        foreach (var o in Overlays)
        {
            Check(clipIds.Contains(o.Clip), "overlay clip");
            Check(o.Cell is >= 1 and <= 255 && o.HliStart is >= 0 and <= uint.MaxValue, "overlay cell");
            Check(o.Mode is "normal" or "wide" or "letterbox" or "panscan", "overlay mode");
            Check(Entry(o.Base), "overlay base");
            Check(o.Buttons.Count <= 36, "overlay buttons");
            foreach (var b in o.Buttons)
                Check(b.N is >= 1 and <= 36 && b.X0 is >= 0 and < 1024 && b.X1 >= b.X0 && b.X1 < 1024 && b.Y0 is >= 0 and < 1024 && b.Y1 >= b.Y0 && b.Y1 < 1024
                      && Entry(b.Select) && Entry(b.Action), "overlay button");
        }
    }
}
