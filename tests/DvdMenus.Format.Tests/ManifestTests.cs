using System.Text;
using DvdMenus.Format.Sidecar;
using Xunit;

namespace DvdMenus.Format.Tests;

public class ManifestTests
{
    internal static Manifest Sample() => new(1, "1.0.0", "0123abcd", "NTSC", 720, 480, new[] { "en" },
        new[]
        {
            new ManifestTitle(1, 1, 1, "Movie (2003).mkv", "main", 810000,
                new[] { new ManifestChapter(1, 1, 1, 0), new ManifestChapter(2, 1, 2, 270000) },
                new[] { new ManifestCell(1, 1, 0, 270000, 0) },
                new[] { new ManifestStream(0, "en", 0), new ManifestStream(1, "de", 1) },
                new[] { new ManifestStream(0, "en", 0, true) }),
        },
        new[] { new ManifestClip("vtsm-1-en-1", "vtsm", 1, "en", 1, "clips/h/vtsm-1-en-1.mp4", null, 90000, 0, false,
            new[] { new ManifestClipCell(1, 0, 90000, 255) }, "4:3") },
        new[] { new ManifestOverlay("vtsm-1-en-1", 1, 0, "normal", "overlays/a/base.png",
            new[] { new ManifestButton(1, 220, 120, 500, 170, "overlays/a/b01-sel.png", "overlays/a/b01-act.png") }) });

    [Fact]
    public void Roundtrips()
    {
        var m = Sample();
        var back = Manifest.Parse(m.ToJson());
        Assert.Equal(m.Titles[0].Chapters[1], back.Titles[0].Chapters[1]);
        Assert.Equal("overlays/a/b01-sel.png", back.Overlays[0].Buttons[0].Select);
        // CI validates this file against docs/schema/dvdmenu-1.schema.json
        var dump = Environment.GetEnvironmentVariable("DVDMENUS_SAMPLE_MANIFEST");
        if (dump is not null) File.WriteAllBytes(dump, m.ToJson());
    }

    [Theory]
    [InlineData("../x.mkv")]
    [InlineData("/etc/x.mkv")]
    [InlineData("a/b.mkv")]
    [InlineData("extras/a/b.mkv")]
    [InlineData("x.exe")]
    [InlineData("a\\b.mkv")]
    public void Rejects_bad_title_files(string file)
    {
        var m = Sample();
        var bad = m with { Titles = new[] { m.Titles[0] with { File = file } } };
        Assert.Throws<SidecarFormatException>(() => Manifest.Parse(bad.ToJson()));
    }

    [Fact]
    public void Rejects_unknown_fields_wrong_version_and_junk()
    {
        var json = Encoding.UTF8.GetString(Sample().ToJson());
        Assert.Throws<SidecarFormatException>(() => Manifest.Parse(Encoding.UTF8.GetBytes(json.Replace("\"formatVersion\": 1", "\"formatVersion\": 2"))));
        Assert.Throws<SidecarFormatException>(() => Manifest.Parse(Encoding.UTF8.GetBytes(json.Replace("{", "{\"evil\":1,", StringComparison.Ordinal))));
        Assert.Throws<SidecarFormatException>(() => Manifest.Parse("null"u8));
        Assert.Throws<SidecarFormatException>(() => Manifest.Parse("[]"u8));
        var deep = new string('[', 100) + new string(']', 100);
        Assert.Throws<SidecarFormatException>(() => Manifest.Parse(Encoding.UTF8.GetBytes(deep)));
    }

    [Fact]
    public void Entries_must_exist_in_the_archive()
    {
        var dir = Directory.CreateTempSubdirectory("dvdmenu-m").FullName;
        try
        {
            var p = Path.Combine(dir, "x.dvdmenu");
            var m = Sample();
            using (var w = SidecarWriter.Create(p)) w.Add("manifest.json", m.ToJson());
            using var a = SidecarArchive.Open(p);
            Assert.Throws<SidecarFormatException>(() => Manifest.Parse(a.ReadAll("manifest.json"), a));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Random_mutations_only_throw_format_exceptions()
    {
        var good = Sample().ToJson();
        var rng = new Random(5);
        for (var i = 0; i < 3000; i++)
        {
            var b = (byte[])good.Clone();
            for (var k = 0; k < 1 + i % 3; k++) b[rng.Next(b.Length)] = (byte)rng.Next(32, 127);
            try { Manifest.Parse(b); }
            catch (SidecarFormatException) { }
        }
    }
}
