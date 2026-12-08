// SPDX-License-Identifier: GPL-2.0-or-later
// DVD title -> MKV time and track map, and its verification against what ffmpeg wrote.
using DvdMenus.Format.Ifo;
using DvdMenus.Format.Sidecar;

namespace DvdMenus.Packager;

public sealed class MapException : Exception
{
    public MapException(string message) : base(message) { }
}

public static class TitleMapper
{
    /// <summary>PGCs of a VTS title in play order (first appearance in the PTT table).</summary>
    public static IReadOnlyList<int> Pgcns(VtsIfo vts, int vtsTtn)
    {
        if (vtsTtn < 1 || vtsTtn > vts.Parts.Count) throw new MapException($"VTS title {vtsTtn} has no part table");
        var list = new List<int>();
        foreach (var p in vts.Parts[vtsTtn - 1]) if (!list.Contains(p.Pgcn)) list.Add(p.Pgcn);
        return list;
    }

    private static Pgc PgcOf(VtsIfo vts, int pgcn) =>
        pgcn >= 1 && pgcn <= vts.TitlePgcs.Count ? vts.TitlePgcs[pgcn - 1].Pgc : throw new MapException($"PGC {pgcn} missing");

    private static bool Plays(CellPlayback c) => !(c.IsAngleBlock && c.BlockMode != 1);

    public static (IReadOnlyList<ManifestCell> Cells, IReadOnlyList<ManifestChapter> Chapters, long Duration) Map(VtsIfo vts, int vtsTtn)
    {
        var cells = new List<ManifestCell>();
        var offsets = new Dictionary<int, long>();
        long mkv = 0;
        foreach (var pgcn in Pgcns(vts, vtsTtn))
        {
            var pgc = PgcOf(vts, pgcn);
            offsets[pgcn] = mkv;
            for (var i = 0; i < pgc.Cells.Count; i++)
            {
                var c = pgc.Cells[i];
                if (!Plays(c)) continue;
                cells.Add(new ManifestCell(pgcn, i + 1, pgc.CellStart(i), c.PlaybackTime.Ticks90k, mkv + pgc.CellStart(i)));
            }
            mkv += Enumerable.Range(0, pgc.Cells.Count).Where(i => Plays(pgc.Cells[i])).Sum(i => pgc.Cells[i].PlaybackTime.Ticks90k);
        }
        var chapters = new List<ManifestChapter>();
        var parts = vts.Parts[vtsTtn - 1];
        for (var k = 0; k < parts.Count; k++)
        {
            var (pgcn, pgn) = (parts[k].Pgcn, parts[k].Pgn);
            var pgc = PgcOf(vts, pgcn);
            if (pgn < 1 || pgn > pgc.ProgramMap.Length) throw new MapException($"chapter {k + 1} points to a missing program");
            chapters.Add(new ManifestChapter(k + 1, pgcn, pgn, offsets[pgcn] + pgc.CellStart(pgc.ProgramMap[pgn - 1] - 1)));
        }
        return (cells, chapters, mkv);
    }

    /// <summary>
    /// Chapter (PTT) ranges to remux separately. FFmpeg's dvdvideo demuxer ends a title at the first still inside it
    /// (a still cell or a PGC still before the title's end), so a title is cut after every chapter that ends in one
    /// and the pieces are joined again. A still in the middle of a chapter can't be cut around: Verify then fails.
    /// </summary>
    public static IReadOnlyList<(int First, int Last)> Segments(VtsIfo vts, int vtsTtn)
    {
        var parts = vts.Parts[vtsTtn - 1];
        var ranges = new List<(int, int)>();
        var first = 1;
        for (var k = 1; k <= parts.Count; k++)
        {
            if (k == parts.Count) break;
            var (pgcn, pgn) = (parts[k - 1].Pgcn, parts[k - 1].Pgn);
            var pgc = PgcOf(vts, pgcn);
            var firstCell = pgc.ProgramMap[pgn - 1] - 1;
            var lastProgram = pgn == pgc.ProgramMap.Length;
            var endCell = lastProgram ? pgc.Cells.Count : pgc.ProgramMap[pgn] - 1; // exclusive
            var still = Enumerable.Range(firstCell, Math.Max(0, endCell - firstCell)).Any(i => Plays(pgc.Cells[i]) && pgc.Cells[i].StillTime > 0)
                        || (lastProgram && pgc.StillTime > 0);
            if (still)
            {
                ranges.Add((first, k));
                first = k + 1;
            }
        }
        ranges.Add((first, parts.Count));
        return ranges;
    }

    /// <summary>FFmpeg metadata file with the disc's chapter marks (90 kHz timebase).</summary>
    public static string FfMetadata(IReadOnlyList<ManifestChapter> chapters, long duration)
    {
        var sb = new System.Text.StringBuilder(";FFMETADATA1\n");
        for (var i = 0; i < chapters.Count; i++)
        {
            var end = i + 1 < chapters.Count ? chapters[i + 1].MkvTime : duration;
            sb.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"[CHAPTER]\nTIMEBASE=1/90000\nSTART={chapters[i].MkvTime}\nEND={end}\ntitle=Chapter {i + 1}\n");
        }
        return sb.ToString();
    }

    /// <summary>Checks ffmpeg's chapter times against the IFO; returns problems (empty = ok).</summary>
    public static List<string> Verify(IReadOnlyList<ManifestChapter> expected, ProbeResult mkv, long duration, bool pal)
    {
        var tol = (pal ? 3600L : 3003L) * 3 / 2; // 1.5 frames
        var problems = new List<string>();
        // a one-chapter title gets no chapter marks in the MKV (FFmpeg writes none): nothing to check
        if (expected.Count == 1 && mkv.Chapters.Count == 0 && expected[0].MkvTime == 0) expected = Array.Empty<ManifestChapter>();
        if (mkv.Chapters.Count != expected.Count)
            problems.Add($"MKV has {mkv.Chapters.Count} chapters, the disc has {expected.Count}");
        for (var i = 0; i < Math.Min(expected.Count, mkv.Chapters.Count); i++)
        {
            var d = mkv.Chapters[i].Start90k - expected[i].MkvTime;
            if (Math.Abs(d) > tol) problems.Add($"chapter {i + 1}: MKV {mkv.Chapters[i].Start90k} vs disc {expected[i].MkvTime} ({d / 90.0:0.0} ms)");
        }
        if (mkv.Duration90k > 0 && Math.Abs(mkv.Duration90k - duration) > 90000)
            problems.Add($"MKV lasts {mkv.Duration90k / 90000.0:0.00} s, the disc title {duration / 90000.0:0.00} s");
        return problems;
    }

    /// <summary>Maps the streams ffmpeg found (in output order) to DVD logical stream numbers.</summary>
    public static (List<ManifestStream> Audio, List<ManifestStream> Subp) Streams(VtsIfo vts, Pgc pgc, ProbeResult source)
    {
        var audio = new List<ManifestStream>();
        var subp = new List<ManifestStream>();
        var ai = 0;
        var si = 0;
        foreach (var s in source.Streams)
        {
            if (s.Type == "audio")
            {
                var phys = (s.DvdId ?? ai) & 7;
                var logical = Enumerable.Range(0, 8).FirstOrDefault(i => pgc.AudioAvailable(i) && pgc.AudioStreamNumber(i) == phys, -1);
                if (logical < 0) logical = Math.Min(ai, 7);
                var lang = logical < vts.Audio.Count ? vts.Audio[logical].Language : "";
                audio.Add(new ManifestStream(logical, lang, ai));
                ai++;
            }
            else if (s.Type == "subtitle")
            {
                var phys = s.DvdId is int id && id is >= 0x20 and <= 0x3F ? id - 0x20 : si;
                var logical = Enumerable.Range(0, 32).FirstOrDefault(i => pgc.SubpAvailable(i) &&
                    Enum.GetValues<SubpDisplay>().Any(m => pgc.SubpStreamNumber(i, m) == phys), -1);
                if (logical < 0) logical = Math.Min(si, 31);
                var attr = logical < vts.Subpictures.Count ? vts.Subpictures[logical] : null;
                subp.Add(new ManifestStream(logical, attr?.Language ?? "", si, attr?.Forced ?? false));
                si++;
            }
        }
        return (audio, subp);
    }
}
