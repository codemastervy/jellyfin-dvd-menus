// SPDX-License-Identifier: GPL-2.0-or-later
// Menu PGCs -> clip descriptions, and their highlight overlays (subpicture + HLI colours) -> PNGs.
using DvdMenus.Format.Ifo;
using DvdMenus.Format.Mpeg;
using DvdMenus.Format.Nav;
using DvdMenus.Format.Overlay;
using DvdMenus.Format.Sidecar;
using DvdMenus.Format.Spu;

namespace DvdMenus.Packager;

public sealed record MenuPgc(string ClipId, string Domain, int Vts, int Lu, string Lang, PgcEntry Entry, VideoAttributes Video)
{
    public Pgc Pgc => Entry.Pgc;
    public string Aspect => Video.Aspect == VideoAspect.Wide16x9 ? "16:9" : "4:3";

    public IReadOnlyList<ManifestClipCell> Cells =>
        Pgc.Cells.Select((c, i) => new ManifestClipCell(i + 1, Pgc.CellStart(i), Pgc.CellStart(i) + c.PlaybackTime.Ticks90k, c.StillTime)).ToList();

    /// <summary>Post command "LinkPGCN self" (or a jump to the same PGC) — a hint for seamless client-side looping.</summary>
    public bool Loops => Pgc.PostCommands.Any(c => c[0] == 0x20 && (c[1] & 0x0F) == 4 && (((c[6] << 8) | c[7]) & 0x7FFF) == Entry.Number);
}

public sealed record OverlayOutput(IReadOnlyList<ManifestOverlay> Overlays, IReadOnlyDictionary<string, byte[]> Files, IReadOnlyList<string> Notes);

public static class MenuExtractor
{
    public static string MenuVob(int vts) => vts == 0 ? "VIDEO_TS.VOB" : $"VTS_{vts:00}_0.VOB";

    public static IEnumerable<MenuPgc> MenuPgcs(IfoFile ifo, int vts)
    {
        var domain = vts == 0 ? "vmgm" : "vtsm";
        for (var lu = 0; lu < ifo.MenuUnits.Count; lu++)
        {
            var unit = ifo.MenuUnits[lu];
            foreach (var e in unit.Pgcs)
                if (e.Pgc.Cells.Count > 0)
                    yield return new MenuPgc($"{domain}-{vts}-{lu + 1}-{e.Number}", domain, vts, lu + 1, unit.Language, e, ifo.MenuVideo);
        }
    }

    public static IReadOnlyList<string> Modes(MenuPgc m) => m.Aspect == "16:9" ? new[] { "wide" } : new[] { "normal" };

    private static int SubpStream(Pgc pgc, string mode)
    {
        if (!pgc.SubpAvailable(0)) return 0;
        return pgc.SubpStreamNumber(0, mode switch
        {
            "wide" => SubpDisplay.Wide,
            "letterbox" => SubpDisplay.Letterbox,
            "panscan" => SubpDisplay.PanScan,
            _ => SubpDisplay.Standard4x3,
        });
    }

    private sealed class Segment
    {
        public required int Cell;
        public required uint HliStart;
        public required Highlight Hli;
        public readonly Dictionary<int, SpuImage> First = new();
    }

    /// <summary>Reads one menu PGC's cells from the menu VOB and renders each highlight segment.</summary>
    public static OverlayOutput Overlays(MenuPgc m, Stream menuVob, long vobLength, int frameWidth, int frameHeight)
    {
        var overlays = new List<ManifestOverlay>();
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var notes = new List<string>();
        var latest = new Dictionary<int, SpuImage>();
        var sector = new byte[2048];
        for (var ci = 0; ci < m.Pgc.Cells.Count; ci++)
        {
            var cell = m.Pgc.Cells[ci];
            if (cell.LastSector < cell.FirstSector || (long)(cell.LastSector + 1) * 2048 > vobLength)
            {
                notes.Add($"{m.ClipId} cell {ci + 1}: sectors outside {MenuVob(m.Vts)}");
                continue;
            }
            var asm = new SpuAssembler();
            Segment? seg = null;
            void Finish()
            {
                if (seg is null) return;
                foreach (var mode in Modes(m))
                {
                    var ss = 0x20 + SubpStream(m.Pgc, mode);
                    var img = seg.First.GetValueOrDefault(ss) ?? latest.GetValueOrDefault(ss);
                    overlays.Add(Render(m, seg, mode, img, frameWidth, frameHeight, files));
                }
            }
            menuVob.Position = (long)cell.FirstSector * 2048;
            for (var s = cell.FirstSector; s <= cell.LastSector; s++)
            {
                menuVob.ReadExactly(sector);
                if (NavPack.TryParse(sector, out var nav))
                {
                    var h = nav.Pci.Highlight;
                    if (h.Status != 0 && h.ButtonCount > 0 && (seg is null || h.StartPtm != seg.HliStart))
                    {
                        Finish();
                        seg = new Segment { Cell = ci + 1, HliStart = h.StartPtm, Hli = h };
                    }
                    continue;
                }
                foreach (var pes in PsDemuxer.ReadPack(sector))
                {
                    if (pes.StreamId != 0xBD || pes.Substream is not (>= 0x20 and <= 0x3F)) continue;
                    var done = asm.Push(pes.Substream.Value, pes.Pts, pes.Payload);
                    if (done is null) continue;
                    SpuImage img;
                    try { img = SpuDecoder.Decode(done.Value.Data); }
                    catch (SpuFormatException e) { notes.Add($"{m.ClipId}: bad subpicture skipped ({e.Message})"); continue; }
                    latest[done.Value.Substream] = img;
                    if (seg is not null) seg.First.TryAdd(done.Value.Substream, img);
                }
            }
            Finish();
        }
        return new OverlayOutput(overlays, files, notes);
    }

    private static ManifestOverlay Render(MenuPgc m, Segment seg, string mode, SpuImage? img, int fw, int fh, Dictionary<string, byte[]> files)
    {
        var dir = $"overlays/{m.ClipId}/c{seg.Cell}-{seg.HliStart}/{mode}";
        string? baseName = null;
        if (img is not null)
        {
            var b = OverlayRenderer.RenderBase(img, m.Pgc.Palette, fw, fh);
            if (!b.IsEmpty())
            {
                baseName = dir + "/base.png";
                files[baseName] = Png.Encode(b);
            }
        }
        var buttons = new List<ManifestButton>();
        var list = seg.Hli.ButtonsFor(mode);
        for (var i = 0; i < list.Count; i++)
        {
            var bt = list[i];
            string? sel = null, act = null;
            if (img is not null && bt.ColorNumber is >= 1 and <= 3 && bt.X1 >= bt.X0 && bt.Y1 >= bt.Y0)
            {
                sel = $"{dir}/b{i + 1:00}-sel.png";
                act = $"{dir}/b{i + 1:00}-act.png";
                files[sel] = Png.Encode(OverlayRenderer.RenderButton(img, m.Pgc.Palette, bt.X0, bt.Y0, bt.X1, bt.Y1, seg.Hli.Colors[bt.ColorNumber - 1, 0]));
                files[act] = Png.Encode(OverlayRenderer.RenderButton(img, m.Pgc.Palette, bt.X0, bt.Y0, bt.X1, bt.Y1, seg.Hli.Colors[bt.ColorNumber - 1, 1]));
            }
            buttons.Add(new ManifestButton(i + 1, Math.Min(bt.X0, 1023), Math.Min(bt.Y0, 1023), Math.Clamp(bt.X1, bt.X0, 1023), Math.Clamp(bt.Y1, bt.Y0, 1023), sel, act));
        }
        return new ManifestOverlay(m.ClipId, seg.Cell, seg.HliStart, mode, baseName, buttons);
    }
}
