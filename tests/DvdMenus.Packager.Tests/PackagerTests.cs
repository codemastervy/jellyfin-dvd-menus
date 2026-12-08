using DvdMenus.Format.Host;
using DvdMenus.Format.Ifo;
using DvdMenus.Format.Sidecar;
using DvdMenus.Packager;
using Xunit;

namespace DvdMenus.Packager.Tests;

internal static class Env
{
    public static string? Discs => Environment.GetEnvironmentVariable("DVDMENUS_TESTDISCS");
    public static string? Host => Environment.GetEnvironmentVariable("DVDMENUS_HOST");
    public static bool Sandbox => Environment.GetEnvironmentVariable("DVDMENUS_HOST_SANDBOX") == "1";

    public static string? Basic()
    {
        if (Discs is null) return null;
        var p = Path.Combine(Discs, "basic");
        return Directory.Exists(p) ? p : throw new DirectoryNotFoundException(p);
    }

    public static string? Disc(string name)
    {
        if (Discs is null) return null;
        var p = Path.Combine(Discs, name);
        if (Directory.Exists(p)) return p;
        return Environment.GetEnvironmentVariable("CI") == "true" ? throw new DirectoryNotFoundException(p) : null;
    }

    public static HostOptions HostOptions => new() { HostPath = Host!, Sandbox = Sandbox, RequestTimeout = TimeSpan.FromSeconds(10) };
}

public class PureTests
{
    [Theory]
    [InlineData("Movie (2003)", "Movie (2003)")]
    [InlineData("../../etc", "_._etc")]
    [InlineData("  .hidden ", "hidden")]
    [InlineData("a/b\\c:d", "a_b_c_d")]
    [InlineData("", "DVD")]
    public void SafeName(string input, string expected) => Assert.Equal(expected, Pipeline.SafeName(input));

    [Fact]
    public void Watch_names_come_from_job_json_or_folder()
    {
        var d = Directory.CreateTempSubdirectory("pk").FullName;
        try
        {
            var a = Path.Combine(d, "Some Film-17");
            Directory.CreateDirectory(a);
            Assert.Equal("Some Film", Watcher.NameFor(a));
            File.WriteAllText(Path.Combine(a, "job.json"), "{\"title\":\"Real Name\",\"year\":\"1999\"}");
            Assert.Equal("Real Name (1999)", Watcher.NameFor(a));
            File.WriteAllText(Path.Combine(a, "job.json"), "{\"title\":\"../x\",\"year\":\"0000\"}");
            Assert.Equal("_x", Watcher.NameFor(a));
        }
        finally { Directory.Delete(d, true); }
    }

    [Fact]
    public void Ffmpeg_arguments_are_argv_arrays_with_the_dvdvideo_options()
    {
        var t = Tools.TitleRemux("/in/disc", 3, "/out/t.mkv");
        Assert.Equal(new[] { "-f", "dvdvideo", "-title", "3", "-angle", "1", "-trim", "0", "-preindex", "1", "-i", "/in/disc" },
            t.Skip(3).Take(12));
        Assert.Contains("-map_chapters", t);
        var m = Tools.MenuH264("/in/disc", 2, 0, 5, new long[] { 0, 135000 }, true, "/o.mp4");
        Assert.Equal(new[] { "-menu", "1", "-menu_lu", "2", "-menu_vts", "0", "-pgc", "5", "-pg", "1" }, m.Skip(5).Take(10));
        Assert.Equal("0,1.5", m[m.IndexOf("-force_key_frames") + 1]);
        var h = Tools.HevcQsv("/a.mkv", "/b.mkv");
        Assert.Equal("hevc_qsv", h[h.IndexOf("-c:v:0") + 1]);
    }

    [Fact]
    public void Titles_with_stills_inside_are_remuxed_in_pieces_and_joined()
    {
        var t = Tools.TitleRemux("/in/disc", 1, "/w/p1.mkv", (4, 6));
        Assert.Equal(new[] { "-chapter_start", "4", "-chapter_end", "6", "-preindex", "1", "-i", "/in/disc" }, t.Skip(11).Take(8));
        Assert.Equal("ffconcat version 1.0\nfile '/w/a.mkv'\nfile '/w/it'\\''s.mkv'\n", Tools.ConcatList(new[] { "/w/a.mkv", "/w/it's.mkv" }));
        var j = Tools.JoinPieces("/w/l.txt", "/w/m.txt", "/w/o.mkv");
        Assert.Equal(new[] { "-f", "concat", "-safe", "0", "-i", "/w/l.txt", "-f", "ffmetadata", "-i", "/w/m.txt" }, j.Skip(3).Take(10));
        Assert.Equal("1", j[j.IndexOf("-map_chapters") + 1]);
        var meta = TitleMapper.FfMetadata(new[] { new ManifestChapter(1, 1, 1, 0), new ManifestChapter(2, 1, 2, 180000) }, 450000);
        Assert.Equal(";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/90000\nSTART=0\nEND=180000\ntitle=Chapter 1\n" +
                     "[CHAPTER]\nTIMEBASE=1/90000\nSTART=180000\nEND=450000\ntitle=Chapter 2\n", meta);
    }

    [Fact]
    public void Segments_cut_after_chapters_that_end_in_a_still()
    {
        var basic = Env.Disc("basic");
        if (basic is null) return;
        using (var src = DvdSource.FromPath(basic))
        {
            var vts = (VtsIfo)IfoFile.Parse(src.ReadAll("VTS_01_0.IFO"));
            Assert.Equal(new[] { (1, vts.Parts[0].Count) }, TitleMapper.Segments(vts, 1));
        }
        var complex = Env.Disc("complex");
        if (complex is null) return;
        using (var src = DvdSource.FromPath(complex))
        {
            var vts = (VtsIfo)IfoFile.Parse(src.ReadAll("VTS_01_0.IFO"));
            Assert.Equal(new[] { (1, 3), (4, 6) }, TitleMapper.Segments(vts, 1)); // cell 3 holds 2 s
            Assert.Equal(new[] { (1, 1) }, TitleMapper.Segments(vts, 2));
        }
    }

    [Fact]
    public void Probe_json_is_parsed()
    {
        var p = Tools.ParseProbe("""
            {"streams":[{"index":0,"codec_type":"video","codec_name":"mpeg2video","id":"0x1e0"},
                        {"index":1,"codec_type":"audio","codec_name":"ac3","id":"0x81","tags":{"language":"deu"}},
                        {"index":2,"codec_type":"subtitle","codec_name":"dvd_subtitle","id":"0x20"}],
             "chapters":[{"start_time":"0.000000","end_time":"3.000000"},{"start_time":"3.000000","end_time":"6.000000"}],
             "format":{"duration":"9.0"}}
            """);
        Assert.Equal(0x81, p.Streams[1].DvdId);
        Assert.Equal(270000, p.Chapters[1].Start90k);
        Assert.Equal(810000, p.Duration90k);
    }
}

public class DiscTests
{
    [Fact]
    public void Folder_source_and_title_map_of_the_test_disc()
    {
        var b = Env.Basic();
        if (b is null) return;
        using var src = DvdSource.FromPath(b);
        Assert.Contains("VTS_01_1.VOB", src.Files);
        Assert.Equal(64, src.DiscId().Length);
        var vts = (VtsIfo)IfoFile.Parse(src.ReadAll("VTS_01_0.IFO"));
        var (cells, chapters, dur) = TitleMapper.Map(vts, 1);
        Assert.Equal(3, chapters.Count);
        Assert.Equal(0, chapters[0].MkvTime);
        Assert.InRange(chapters[1].MkvTime, 269000, 271000);
        Assert.Equal(3, cells.Count);
        Assert.InRange(dur, 8 * 90000, 10 * 90000);
        // ffmpeg's chapters equal the IFO: verification passes; shifted ones fail
        var ok = new ProbeResult(Array.Empty<ProbeStream>(), chapters.Select(c => new ProbeChapter(c.MkvTime, 0)).ToList(), dur);
        Assert.Empty(TitleMapper.Verify(chapters, ok, dur, false));
        var bad = ok with { Chapters = ok.Chapters.Select((c, i) => i == 1 ? c with { Start90k = c.Start90k + 9000 } : c).ToList() };
        Assert.Single(TitleMapper.Verify(chapters, bad, dur, false));
    }

    [Fact]
    public void One_chapter_title_without_chapter_marks_passes()
    {
        var one = new[] { new ManifestChapter(1, 1, 1, 0) };
        var mkv = new ProbeResult(Array.Empty<ProbeStream>(), Array.Empty<ProbeChapter>(), 360000);
        Assert.Empty(TitleMapper.Verify(one, mkv, 360000, false));
        var two = new[] { new ManifestChapter(1, 1, 1, 0), new ManifestChapter(2, 1, 2, 180000) };
        Assert.Single(TitleMapper.Verify(two, mkv, 360000, false));
        Assert.Single(TitleMapper.Verify(one, mkv with { Duration90k = 540000 }, 360000, false));
    }

    [Fact]
    public void Stream_map_uses_dvd_stream_ids()
    {
        var b = Env.Basic();
        if (b is null) return;
        using var src = DvdSource.FromPath(b);
        var vts = (VtsIfo)IfoFile.Parse(src.ReadAll("VTS_01_0.IFO"));
        var probe = new ProbeResult(new[]
        {
            new ProbeStream(0, "video", "mpeg2video", 0x1E0, null),
            new ProbeStream(1, "audio", "ac3", 0x80, null),
            new ProbeStream(2, "audio", "ac3", 0x81, null),
        }, Array.Empty<ProbeChapter>(), 0);
        var (audio, _) = TitleMapper.Streams(vts, vts.TitlePgcs[0].Pgc, probe);
        Assert.Equal(new[] { (0, "en", 0), (1, "de", 1) }, audio.Select(a => (a.DvdStream, a.Lang, a.MkvOrder)));
    }

    [Fact]
    public void Overlays_are_rendered_for_each_highlight_segment()
    {
        var b = Env.Basic();
        if (b is null) return;
        using var src = DvdSource.FromPath(b);
        var vts = (VtsIfo)IfoFile.Parse(src.ReadAll("VTS_01_0.IFO"));
        var menus = MenuExtractor.MenuPgcs(vts, 1).ToList();
        Assert.Equal(3, menus.Count);
        var root = menus.Single(m => m.Entry.MenuType == MenuType.Root);
        using var vob = src.Open("VTS_01_0.VOB");
        var o = MenuExtractor.Overlays(root, vob, src.Length("VTS_01_0.VOB"), 720, 480);
        var ov = Assert.Single(o.Overlays);
        Assert.Equal("normal", ov.Mode);
        Assert.NotNull(ov.Base);
        Assert.Equal(4, ov.Buttons.Count);
        Assert.All(ov.Buttons, bt => Assert.NotNull(bt.Select));
        Assert.True(o.Files.ContainsKey(ov.Buttons[0].Select!));
        var motion = menus.Single(m => m.Entry.MenuType == MenuType.Part);
        Assert.True(motion.Loops);
    }

    private static string NavSidecar(DvdSource src, string dir)
    {
        var p = Path.Combine(dir, "nav.dvdmenu");
        using (var w = SidecarWriter.Create(p)) Pipeline.WriteNavEntries(src, w);
        return p;
    }

    [Fact]
    public void Explorer_finds_both_titles_through_the_menus()
    {
        var b = Env.Basic();
        if (b is null || Env.Host is null) return;
        var d = Directory.CreateTempSubdirectory("pk").FullName;
        try
        {
            using var src = DvdSource.FromPath(b);
            var nav = NavSidecar(src, d);
            var ex = new Explorer(() => HostClient.StartSidecar(Env.HostOptions, nav)).Run();
            Assert.Empty(ex.Problems);
            Assert.Equal(new[] { 1, 2 }, ex.Titles.Select(t => t.Ttn));
            Assert.All(ex.Titles, t => Assert.False(t.BeforeAnyButton));
            var p = new Pipeline(new PackagerOptions { Source = b, Library = d, Name = "Test Disc (2026)", HostPath = Env.Host, HostSandbox = Env.Sandbox },
                new Tools(), _ => { }).MakePlan(src, nav);
            Assert.True(p.Explored);
            Assert.Equal("main", p.Titles[0].Kind);
            Assert.Equal("Test Disc (2026).mkv", p.Titles[0].File);
            Assert.Equal("extras/Disc title 02.mkv", p.Titles[1].File);
        }
        finally { Directory.Delete(d, true); }
    }

    [Fact]
    public void Verify_finds_no_difference_between_disc_and_skeleton_sidecar()
    {
        var b = Env.Basic();
        if (b is null || Env.Host is null) return;
        var d = Directory.CreateTempSubdirectory("pk").FullName;
        try
        {
            using var src = DvdSource.FromPath(b);
            var nav = NavSidecar(src, d);
            var r = new Verifier(Env.HostOptions, _ => { }).Run(b, nav, randomWalks: 40);
            Assert.True(r.Mismatches.Count == 0, string.Join("\n", r.Mismatches));
            Assert.True(r.Steps > 100);
        }
        finally { Directory.Delete(d, true); }
    }

    [Fact]
    public void Verify_notices_a_broken_skeleton()
    {
        var b = Env.Basic();
        if (b is null || Env.Host is null) return;
        var d = Directory.CreateTempSubdirectory("pk").FullName;
        try
        {
            using var src = DvdSource.FromPath(b);
            var nav = Path.Combine(d, "bad.dvdmenu");
            using (var w = SidecarWriter.Create(nav))
            {
                foreach (var f in src.Files)
                {
                    if (f == "VTS_01_1.VOB")
                    {
                        // a skeleton that lost every second NAV pack
                        using var s = src.Open(f);
                        var full = Skeleton.Build(s, src.Length(f));
                        var count = BitConverter.ToUInt32(full, 16);
                        var keep = new MemoryStream();
                        keep.Write(full, 0, 32);
                        uint kept = 0;
                        for (var i = 0; i < count; i++)
                            if (i % 2 == 0) { keep.Write(full, 32 + i * 2052, 2052); kept++; }
                        var arr = keep.ToArray();
                        BitConverter.GetBytes(kept).CopyTo(arr, 16);
                        w.Add("skel/VTS_01_1.SKL", arr);
                    }
                    else if (f.EndsWith(".IFO") || f.EndsWith(".BUP")) w.Add("ifo/" + f, src.ReadAll(f));
                    else if (f.EndsWith("_0.VOB") || f == "VIDEO_TS.VOB") w.Add("vob/" + f, src.ReadAll(f));
                }
            }
            var r = new Verifier(Env.HostOptions, _ => { }).Run(b, nav, randomWalks: 10);
            Assert.NotEmpty(r.Mismatches);
        }
        finally { Directory.Delete(d, true); }
    }
}
