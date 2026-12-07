using System.IO.Compression;
using System.Text;
using DvdMenus.Format.Overlay;
using DvdMenus.Format.Sidecar;
using Xunit;

namespace DvdMenus.Format.Tests;

public sealed class SidecarTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dvdmenu-test").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Path(string name) => System.IO.Path.Combine(_dir, name);

    [Fact]
    public void Writer_output_reads_back_with_offsets_for_range_serving()
    {
        var p = Path("ok.dvdmenu");
        using (var w = SidecarWriter.Create(p))
        {
            w.Add("manifest.json", Encoding.UTF8.GetBytes("{\"formatVersion\":1}"));
            w.Add("ifo/VIDEO_TS.IFO", new byte[4096]);
            using var s = new MemoryStream(Enumerable.Range(0, 100_000).Select(i => (byte)i).ToArray());
            w.Add("clips/h/vtsm-1-1-1.mp4", s);
        }
        using var r = SidecarArchive.Open(p);
        Assert.Equal(3, r.Entries.Count);
        var clip = r.Get("clips/h/vtsm-1-1-1.mp4")!;
        Assert.Equal(100_000, clip.Length);
        using var f = File.OpenRead(p);
        f.Position = clip.DataOffset + 500;
        Assert.Equal((byte)(500 % 256), f.ReadByte());
        Assert.Equal(64, clip.Sha256.Length);
        Assert.Equal("{\"formatVersion\":1}", Encoding.UTF8.GetString(r.ReadAll("manifest.json")));
        Assert.True(r.Verify("clips/h/vtsm-1-1-1.mp4"));
    }

    [Fact]
    public void System_zip_can_read_what_we_write()
    {
        var p = Path("compat.dvdmenu");
        using (var w = SidecarWriter.Create(p)) w.Add("a/b.txt", Encoding.ASCII.GetBytes("hello"));
        using var z = ZipFile.OpenRead(p);
        Assert.Equal("hello", new StreamReader(z.GetEntry("a/b.txt")!.Open()).ReadToEnd());
    }

    [Theory]
    [InlineData("../evil")]
    [InlineData("/abs")]
    [InlineData("a/../../b")]
    [InlineData("a\\b")]
    [InlineData("sp ace")]
    [InlineData("a//b")]
    [InlineData("")]
    public void Writer_refuses_bad_names(string name)
    {
        using var w = SidecarWriter.Create(Path("bad.dvdmenu"));
        Assert.Throws<SidecarFormatException>(() => w.Add(name, new byte[1]));
    }

    private string SystemZip(Action<ZipArchive> fill, string? comment = null)
    {
        var p = Path(Guid.NewGuid().ToString("N") + ".zip");
        using (var z = ZipFile.Open(p, ZipArchiveMode.Create))
        {
            fill(z);
            if (comment is not null) z.Comment = comment;
        }
        return p;
    }

    private static void Put(ZipArchive z, string name, byte[] data, CompressionLevel level = CompressionLevel.NoCompression)
    {
        using var s = z.CreateEntry(name, level).Open();
        s.Write(data);
    }

    [Fact]
    public void Reader_rejects_zip_slip_names()
    {
        var p = SystemZip(z => Put(z, "../../etc/passwd", new byte[10]));
        Assert.Throws<SidecarFormatException>(() => SidecarArchive.Open(p));
    }

    [Fact]
    public void Reader_rejects_compressed_entries()
    {
        var p = SystemZip(z => Put(z, "ifo/VIDEO_TS.IFO", new byte[5000], CompressionLevel.Optimal));
        Assert.Throws<SidecarFormatException>(() => SidecarArchive.Open(p));
    }

    [Fact]
    public void Reader_rejects_comments_and_trailing_bytes()
    {
        var p = SystemZip(z => Put(z, "a", new byte[1]), comment: "hi");
        Assert.Throws<SidecarFormatException>(() => SidecarArchive.Open(p));
    }

    [Fact]
    public void Reader_rejects_too_many_entries()
    {
        var limits = new SidecarLimits { MaxEntries = 5 };
        var p = SystemZip(z => { for (var i = 0; i < 6; i++) Put(z, $"e{i}", new byte[1]); });
        Assert.Throws<SidecarFormatException>(() => SidecarArchive.Open(p, limits));
    }

    [Fact]
    public void Reader_rejects_oversized_manifest_and_total()
    {
        var p = SystemZip(z => Put(z, "manifest.json", new byte[3 * 1024 * 1024]));
        Assert.Throws<SidecarFormatException>(() => SidecarArchive.Open(p));
        var p2 = SystemZip(z => Put(z, "x", new byte[2000]));
        Assert.Throws<SidecarFormatException>(() => SidecarArchive.Open(p2, new SidecarLimits { MaxTotalBytes = 1000 }));
    }

    [Fact]
    public void Reader_survives_random_corruption()
    {
        var p = Path("c.dvdmenu");
        using (var w = SidecarWriter.Create(p))
        {
            w.Add("manifest.json", Encoding.UTF8.GetBytes("{}"));
            for (var i = 0; i < 5; i++) w.Add($"clips/h/c{i}.mp4", new byte[3000]);
        }
        var good = File.ReadAllBytes(p);
        var rng = new Random(11);
        for (var i = 0; i < 2000; i++)
        {
            var b = (byte[])good.Clone();
            for (var k = 0; k < 1 + i % 4; k++) b[rng.Next(b.Length)] = (byte)rng.Next(256);
            var q = Path("flip.dvdmenu");
            File.WriteAllBytes(q, b);
            try { using var _ = SidecarArchive.Open(q); }
            catch (SidecarFormatException) { }
        }
    }

    [Fact]
    public void Skeleton_keeps_only_nav_packs_in_documented_layout()
    {
        var vob = new MemoryStream();
        for (var i = 0; i < 10; i++)
        {
            var sector = i % 4 == 0 ? Synthetic.NavPack((uint)i, (uint)(i * 1000), (uint)(i * 1000 + 900)) : new byte[2048];
            vob.Write(sector);
        }
        vob.Position = 0;
        var skel = Skeleton.Build(vob, 10 * 2048);
        Assert.Equal("DVDSKEL1", Encoding.ASCII.GetString(skel, 0, 8));
        Assert.Equal(1u, BitConverter.ToUInt32(skel, 8));
        Assert.Equal(10u, BitConverter.ToUInt32(skel, 12));
        Assert.Equal(3u, BitConverter.ToUInt32(skel, 16));
        Assert.Equal(32 + 3 * 2052, skel.Length);
        Assert.Equal(4u, BitConverter.ToUInt32(skel, 32 + 2052));
        Assert.True(Skeleton.IsNavPack(skel.AsSpan(32 + 4, 2048)));
    }

    [Fact]
    public void Ycrcb_to_rgb_matches_bt601_limited()
    {
        Assert.Equal((0, 0, 0), Colors.YCrCbToRgb(0x00108080));
        Assert.Equal((255, 255, 255), Colors.YCrCbToRgb(0x00EB8080));
        var (r, g, b) = Colors.YCrCbToRgb(0x0051F05A); // BT.601 red
        Assert.InRange(r, 250, 255);
        Assert.InRange(g, 0, 5);
        Assert.InRange(b, 0, 5);
    }

    [Fact]
    public void Overlay_renders_spu_colors_and_recolors_selected_button()
    {
        var px = new byte[10, 20];
        for (var y = 0; y < 10; y++) for (var x = 0; x < 20; x++) px[y, x] = (byte)(x < 10 ? 1 : 2);
        var img = Spu.SpuDecoder.Decode(Synthetic.Spu(px, 100, 50, new byte[] { 0, 1, 2, 3 }, new byte[] { 0, 15, 15, 15 }));
        var palette = new uint[16];
        palette[1] = 0x00EB8080; // white
        palette[2] = 0x00108080; // black
        palette[5] = 0x0051F05A; // red
        var frame = OverlayRenderer.RenderBase(img, palette, 720, 480);
        Assert.Equal(720, frame.Width);
        Assert.Equal((byte)255, frame.Pixel(100, 50).R);
        Assert.Equal((byte)255, frame.Pixel(100, 50).A);
        Assert.Equal((byte)0, frame.Pixel(115, 50).R);
        Assert.Equal((byte)0, frame.Pixel(0, 0).A);
        // selection colour: pixel value 1 -> palette 5 (red), contrast 15; value 2 -> transparent
        var coli = (0x0F50u << 16) | 0x0F00u; // colors [3]=0 [2]=F [1]=5 [0]=0 ; contrast [3]=0 [2]=F [1]=0 [0]=0
        coli = (0x0050u << 16) | 0x00F0u;     // value1 -> colour 5, contrast 15; others 0
        var crop = OverlayRenderer.RenderButton(img, palette, 100, 50, 109, 59, coli);
        Assert.Equal(10, crop.Width);
        Assert.Equal(10, crop.Height);
        var p0 = crop.Pixel(0, 0);
        Assert.True(p0.R > 240 && p0.G < 10 && p0.A == 255);
        var png = Png.Encode(crop);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, png[..4]);
    }
}
