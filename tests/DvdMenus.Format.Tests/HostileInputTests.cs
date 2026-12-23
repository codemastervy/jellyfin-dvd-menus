using DvdMenus.Format.Host;
using DvdMenus.Format.Ifo;
using DvdMenus.Format.Mpeg;
using DvdMenus.Format.Nav;
using DvdMenus.Format.Sidecar;
using DvdMenus.Format.Spu;
using Xunit;

namespace DvdMenus.Format.Tests;

/// <summary>Random damage to every parser: only the parser's own exception may come out, and quickly.</summary>
public class HostileInputTests
{
    private static byte[] Damage(Random r, byte[] good)
    {
        var b = (byte[])good.Clone();
        for (var k = r.Next(1, 12); k > 0; k--) b[r.Next(b.Length)] = (byte)(r.Next(3) == 0 ? 0xFF : r.Next(256));
        return r.Next(8) == 0 ? b[..r.Next(b.Length)] : b;
    }

    private static void Run<T>(byte[] good, Action<byte[]> parse, int rounds = 4000) where T : Exception
    {
        var r = new Random(20261224);
        for (var i = 0; i < rounds; i++)
        {
            var b = Damage(r, good);
            try { parse(b); }
            catch (T) { }
        }
    }

    [Fact]
    public void Ifo_files()
    {
        foreach (var f in Discs("*.IFO")) Run<IfoFormatException>(File.ReadAllBytes(f), b => IfoFile.Parse(b), 1500);
        Run<IfoFormatException>(new byte[4096], b => { "DVDVIDEO-VMG"u8.CopyTo(b.Length > 12 ? b : new byte[12]); IfoFile.Parse(b); });
    }

    [Fact]
    public void Subpictures()
    {
        // size 34, control at 14: a 4x2 picture, then display area, offsets and start
        byte[] spu =
        {
            0, 34, 0, 14, 0x41, 0x42, 0x43, 0x11, 0x41, 0x42, 0x43, 0x11, 0, 0,
            0, 0, 0, 14, 0x05, 0, 0, 3, 0, 0, 1, 0x06, 0, 4, 0, 8, 0x01, 0xFF, 0, 0,
        };
        Assert.Equal(4, SpuDecoder.Decode(spu).Width);
        Run<SpuFormatException>(spu, b => SpuDecoder.Decode(b), 40000);
    }

    [Fact]
    public void Menu_sectors()
    {
        var r = new Random(7);
        foreach (var f in Discs("*_0.VOB"))
        {
            var all = File.ReadAllBytes(f);
            for (var i = 0; i < 3000; i++)
            {
                var s = Damage(r, all.AsSpan(r.Next(all.Length / 2048) * 2048, 2048).ToArray());
                NavPack.TryParse(s, out _);
                foreach (var pes in PsDemuxer.ReadPack(s)) _ = pes.Payload.Length;
            }
        }
    }

    [Fact]
    public void Sidecars()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var w = SidecarWriter.Create(path))
            {
                w.Add("ifo/VIDEO_TS.IFO", new byte[300]);
                w.Add("manifest.json", "{\"formatVersion\":1}"u8);
            }
            var good = File.ReadAllBytes(path);
            Run<SidecarFormatException>(good, b =>
            {
                File.WriteAllBytes(path, b);
                using var a = SidecarArchive.Open(path);
                foreach (var e in a.Entries) a.Verify(e.Name);
                Manifest.Parse(a.ReadAll("manifest.json"), a);
            }, 1500);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Helper_output_is_read_in_bounded_lines()
    {
        var r = new HostClient.LineReader(new StringReader("one\n\n" + new string('x', 20000) + "\nlast"));
        Assert.Equal("one", await r.ReadLineAsync(default));
        Assert.Equal("", await r.ReadLineAsync(default));
        Assert.Equal(20000, (await r.ReadLineAsync(default))!.Length);
        Assert.Equal("last", await r.ReadLineAsync(default));
        Assert.Null(await r.ReadLineAsync(default));
        var endless = new HostClient.LineReader(new StringReader(new string('y', HostClient.LineReader.MaxLine + 10)));
        await Assert.ThrowsAsync<HostException>(async () => await endless.ReadLineAsync(default));
    }

    private static IEnumerable<string> Discs(string pattern) =>
        Environment.GetEnvironmentVariable("DVDMENUS_TESTDISCS") is { } d && Directory.Exists(d)
            ? Directory.EnumerateFiles(d, pattern, SearchOption.AllDirectories) : Array.Empty<string>();
}
