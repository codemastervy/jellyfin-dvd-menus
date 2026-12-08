// SPDX-License-Identifier: GPL-2.0-or-later
// Pure mapping from libdvdnav's state (dvdnav-host) + the sidecar manifest to what clients show. Unit-tested.
using DvdMenus.Format.Host;
using DvdMenus.Format.Sidecar;

namespace Jellyfin.Plugin.DvdMenus.Sessions;

public sealed record MenuButtonDto(int N, int X0, int Y0, int X1, int Y1, int Up, int Down, int Left, int Right, bool Auto, string? Select, string? Action);

/// <summary>A menu to show: clip, the window of it that is current, and the buttons valid now.</summary>
public sealed record MenuDto(
    string? ClipId, string? H264, string? Mpeg2, string Aspect, string Mode, bool Loop, long ClipDuration,
    int Cell, long CellStart, long CellEnd, long Time, int Still, long? NextSync,
    IReadOnlyList<MenuButtonDto> Buttons, int Highlighted, string? Base, int FrameWidth, int FrameHeight, bool Restart);

/// <summary>A title to play: the Jellyfin item, where to start, which tracks.</summary>
public sealed record PlayDto(
    string ItemId, string? MediaSourceId, long StartTicks, long EndTicks, int? AudioStreamIndex, int? SubtitleStreamIndex,
    int Ttn, IReadOnlyList<long> SyncTicks);

public sealed record StateDto(string SessionId, long Version, string Mode, MenuDto? Menu, PlayDto? Play, string? Error);

public sealed record PlayTarget(ManifestTitle Title, long Mkv90k, int? AudioOrder, int? SubtitleOrder);

public static class StateMapper
{
    public const long TicksPer90k = 1000; // 10 MHz ticks = 90 kHz * 1000 / 9
    public static long ToTicks(long t90k) => t90k * 1000 / 9;
    public static long To90k(long ticks) => ticks * 9 / 1000;

    /// <summary>
    /// The clip libdvdnav is showing: menus come in language units per domain (VMGM and each title set list their
    /// own languages, in their own order). Like libdvdnav, use the unit in the menu language, else the first one.
    /// </summary>
    public static ManifestClip? Clip(Manifest m, HostState s, string? menuLang)
    {
        var domain = s.Domain switch { "VMGM" => "vmgm", "VTSM" => "vtsm", _ => null };
        if (domain is null) return null;
        var vts = domain == "vmgm" ? 0 : s.Vts;
        var all = m.Clips.Where(c => c.Domain == domain && c.Vts == vts && c.Pgcn == s.Pgcn).ToList();
        return all.FirstOrDefault(c => menuLang is not null && c.Lang == menuLang)
               ?? all.OrderBy(c => LuOf(c.Id)).FirstOrDefault();
    }

    /// <summary>The language unit number in a clip id ("vtsm-1-2-3" = unit 2).</summary>
    public static int LuOf(string clipId)
    {
        var parts = clipId.Split('-');
        return parts.Length == 4 && int.TryParse(parts[2], out var lu) ? lu : int.MaxValue;
    }

    public static string Asset(Guid itemId, string? entry) => entry is null ? null! : $"DvdMenus/Assets/{itemId:N}/{entry}";

    /// <summary>Clip time of a presentation timestamp in the current VOBU (PGC time + offset into the VOBU).</summary>
    public static long ClipTimeOfPts(HostState s, long pts)
    {
        if (s.Vobu is not { Length: 2 }) return s.Time;
        return s.Time + Math.Max(0, pts - s.Vobu[0]);
    }

    public static MenuDto Menu(Manifest m, HostState s, Guid itemId, string? menuLang)
    {
        var clip = Clip(m, s, menuLang);
        var mode = clip?.Aspect == "16:9" ? "wide" : "normal";
        var cell = clip?.Cells.FirstOrDefault(c => c.Cell == s.Cell);
        var cellStart = cell?.Start ?? s.Time;
        var cellEnd = cell?.End ?? s.Time;
        var buttons = new List<MenuButtonDto>();
        string? baseImg = null;
        var overlays = clip is null ? new List<ManifestOverlay>()
            : m.Overlays.Where(o => o.Clip == clip.Id && o.Cell == s.Cell && o.Mode == mode).OrderBy(o => o.HliStart).ToList();
        if (s.Buttons is { N: > 0 } b)
        {
            var ov = overlays.FirstOrDefault(o => o.HliStart == b.SPtm);
            baseImg = ov?.Base;
            for (var i = 0; i < b.List.Count; i++)
            {
                var hb = b.List[i];
                var ob = ov?.Buttons.FirstOrDefault(x => x.N == i + 1);
                buttons.Add(new MenuButtonDto(i + 1, hb.X0, hb.Y0, hb.X1, hb.Y1, hb.Up, hb.Down, hb.Left, hb.Right, hb.Auto == 1,
                    ob?.Select is null ? null : Asset(itemId, ob.Select), ob?.Action is null ? null : Asset(itemId, ob.Action)));
            }
        }
        long? next = null;
        if (s.Phase != "still")
        {
            next = cellEnd;
            if (s.Vobu is { Length: 2 })
            {
                var pts = s.Vobu[0];
                // the next highlight segment in this cell, or the end of the current one
                var upcoming = overlays.Select(o => (long)o.HliStart).Where(p => p > pts).DefaultIfEmpty(long.MaxValue).Min();
                if (upcoming != long.MaxValue) next = Math.Min(next.Value, ClipTimeOfPts(s, upcoming));
                if (s.Buttons is { EPtm: > 0 and < uint.MaxValue } bb && bb.EPtm > pts) next = Math.Min(next.Value, ClipTimeOfPts(s, bb.EPtm));
                if (overlays.Count == 0 && (s.Buttons is null || s.Buttons.N == 0)) next = Math.Min(next.Value, cellEnd);
            }
            if (next <= s.Time) next = s.Time + 9000; // never ask for "now": at least 0.1 s ahead
        }
        return new MenuDto(clip?.Id, clip is null ? null : Asset(itemId, clip.H264), clip?.Mpeg2 is null ? null : Asset(itemId, clip.Mpeg2),
            clip?.Aspect ?? "4:3", mode, clip?.Loop ?? false, clip?.Duration ?? 0, s.Cell, cellStart, cellEnd, s.Time,
            s.Phase == "still" ? s.Still : -1, next, buttons, s.Buttons?.Cur ?? 0, baseImg is null ? null : Asset(itemId, baseImg),
            m.FrameWidth, m.FrameHeight, s.Hop == 1);
    }

    /// <summary>Where in which MKV the VM is (title domain).</summary>
    public static PlayTarget? Play(Manifest m, HostState s)
    {
        var t = m.Titles.FirstOrDefault(x => x.Ttn == s.Title);
        if (t is null) return null;
        var c = t.Cells.FirstOrDefault(x => x.Pgcn == s.Pgcn && x.Cell == s.Cell)
                ?? t.Cells.Where(x => x.Pgcn == s.Pgcn && x.DvdStart <= s.Time).OrderByDescending(x => x.DvdStart).FirstOrDefault();
        var mkv = c is null ? 0 : c.MkvStart + Math.Max(0, s.Time - c.DvdStart);
        int? audio = null, sub = null;
        if (s.Sprm is { Length: >= 3 })
        {
            // SPRM1 = 15 (the disc chose nothing): a player takes the stream in the preferred audio language
            // (SPRM16, set by INIT audio=xx), else the lowest one listed. libdvdnav leaves this to the player.
            var a = t.Audio.FirstOrDefault(x => x.DvdStream == s.Sprm[1])
                    ?? (s.Sprm.Length > 16 ? t.Audio.Where(x => x.Lang == LangCode(s.Sprm[16])).OrderBy(x => x.DvdStream).FirstOrDefault() : null)
                    ?? t.Audio.OrderBy(x => x.DvdStream).FirstOrDefault();
            audio = a?.MkvOrder;
            var sp = s.Sprm[2];
            if ((sp & 0x40) != 0)
            {
                var e = t.Subpictures.FirstOrDefault(x => x.DvdStream == (sp & 0x3F));
                sub = e?.MkvOrder;
            }
        }
        return new PlayTarget(t, Math.Min(mkv, t.Duration), audio, sub);
    }

    /// <summary>A language SPRM (two ASCII letters, big-endian) as "en", or null.</summary>
    public static string? LangCode(int sprm)
    {
        char a = (char)((sprm >> 8) & 0xFF), b = (char)(sprm & 0xFF);
        return char.IsAsciiLetterLower(a) && char.IsAsciiLetterLower(b) ? new string(new[] { a, b }) : null;
    }

    /// <summary>MKV times the server must hear about: every cell end and the title end.</summary>
    public static IReadOnlyList<long> SyncPoints(ManifestTitle t) =>
        t.Cells.Select(c => c.MkvStart + c.DvdDuration).Append(t.Duration).Where(x => x > 0).Distinct().Order().Select(ToTicks).ToList();

    /// <summary>The PGC time to advance libdvdnav to for an MKV position (same PGC as the host is in).</summary>
    public static long PgcTimeOf(ManifestTitle t, int pgcn, long mkv90k)
    {
        var cells = t.Cells.Where(c => c.Pgcn == pgcn).OrderBy(c => c.MkvStart).ToList();
        if (cells.Count == 0) return mkv90k;
        var c = cells.LastOrDefault(x => x.MkvStart <= mkv90k) ?? cells[0];
        return c.DvdStart + Math.Max(0, mkv90k - c.MkvStart);
    }
}
