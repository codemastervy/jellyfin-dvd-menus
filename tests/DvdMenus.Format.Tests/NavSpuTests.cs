using DvdMenus.Format.Mpeg;
using DvdMenus.Format.Nav;
using DvdMenus.Format.Spu;
using Xunit;

namespace DvdMenus.Format.Tests;

public class NavTests
{
    [Fact]
    public void Parses_pci_buttons_and_dsi()
    {
        var colit = new uint[3, 2] { { 0x3210FFF0, 0x7654FF00 }, { 0, 0 }, { 0, 0 } };
        var sector = Synthetic.NavPack(1234, 90000, 135000, 2, 90000,
            new[] { (220, 120, 500, 170, 2, 2, 1, 1, 1, 0), (220, 190, 500, 240, 1, 1, 2, 2, 1, 1) }, colit, vobId: 3, cellId: 2);
        Assert.True(NavPack.TryParse(sector, out var nav));
        Assert.Equal(1234u, nav.Pci.Lbn);
        Assert.Equal(90000u, nav.Pci.VobuStartPtm);
        Assert.Equal(135000u, nav.Pci.VobuEndPtm);
        var hli = nav.Pci.Highlight;
        Assert.Equal(1, hli.Status);
        Assert.Equal(2, hli.ButtonCount);
        Assert.Equal(1, hli.GroupCount);
        Assert.Equal(1, hli.ForcedSelect);
        Assert.Equal(0x3210FFF0u, hli.Colors[0, 0]);
        Assert.Equal(0x7654FF00u, hli.Colors[0, 1]);
        var b1 = hli.Buttons[0];
        Assert.Equal((220, 120, 500, 170), (b1.X0, b1.Y0, b1.X1, b1.Y1));
        Assert.Equal((2, 2, 1, 1), (b1.Up, b1.Down, b1.Left, b1.Right));
        Assert.Equal(1, b1.ColorNumber);
        Assert.False(b1.AutoAction);
        Assert.True(hli.Buttons[1].AutoAction);
        Assert.Equal(0x30, hli.Buttons[0].Command[0]);
        Assert.Equal(1234u, nav.Dsi.Lbn);
        Assert.Equal(3, nav.Dsi.VobId);
        Assert.Equal(2, nav.Dsi.CellId);
    }

    [Fact]
    public void Non_nav_sectors_are_rejected()
    {
        Assert.False(NavPack.TryParse(new byte[2048], out _));
        Assert.False(NavPack.TryParse(new byte[100], out _));
        var s = Synthetic.NavPack(1, 0, 0);
        s[1030] = 0x05;
        Assert.False(NavPack.TryParse(s, out _));
    }

    [Fact]
    public void Button_count_is_clamped_to_36()
    {
        var s = Synthetic.NavPack(1, 0, 10, 2, 0, new[] { (0, 0, 1, 1, 1, 1, 1, 1, 1, 0), (0, 0, 1, 1, 1, 1, 1, 1, 1, 0) });
        s[45 + 113] = 63;
        Assert.True(NavPack.TryParse(s, out var nav));
        Assert.Equal(36, nav.Pci.Highlight.Buttons.Count);
    }
}

public class SpuTests
{
    private static byte[,] Pattern(int w, int h)
    {
        var px = new byte[h, w];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                px[y, x] = (byte)(x < 3 ? 0 : x < 20 ? 1 : (x + y) % 7 == 0 ? 3 : x > w - 5 ? 2 : 0);
        return px;
    }

    [Fact]
    public void Decodes_rle_both_fields_colors_and_contrast()
    {
        var px = Pattern(300, 41);
        var data = Synthetic.Spu(px, 100, 60, new byte[] { 0, 5, 9, 15 }, new byte[] { 0, 15, 8, 15 });
        var img = SpuDecoder.Decode(data);
        Assert.Equal(100, img.X);
        Assert.Equal(60, img.Y);
        Assert.Equal(300, img.Width);
        Assert.Equal(41, img.Height);
        Assert.Equal(new byte[] { 0, 5, 9, 15 }, img.ColorIndex);
        Assert.Equal(new byte[] { 0, 15, 8, 15 }, img.Contrast);
        Assert.True(img.Forced);
        for (var y = 0; y < 41; y++)
            for (var x = 0; x < 300; x++)
                Assert.Equal(px[y, x], img.Pixels[y * 300 + x]);
    }

    [Fact]
    public void Reads_stop_delay()
    {
        var data = Synthetic.Spu(Pattern(16, 4), 0, 0, new byte[] { 0, 1, 2, 3 }, new byte[] { 15, 15, 15, 15 }, forced: false, stopDelay: 500);
        var img = SpuDecoder.Decode(data);
        Assert.False(img.Forced);
        Assert.Equal(500, img.StopDelay);
    }

    [Fact]
    public void Malformed_packets_throw_format_exception_and_never_hang()
    {
        var good = Synthetic.Spu(Pattern(64, 10), 10, 10, new byte[] { 0, 1, 2, 3 }, new byte[] { 0, 15, 15, 15 });
        var rng = new Random(7);
        for (var i = 0; i < 5000; i++)
        {
            var b = (byte[])good.Clone();
            for (var k = 0; k < 1 + i % 5; k++) b[rng.Next(b.Length)] = (byte)rng.Next(256);
            try { SpuDecoder.Decode(b); }
            catch (SpuFormatException) { }
        }
        Assert.Throws<SpuFormatException>(() => SpuDecoder.Decode(new byte[3]));
    }

    [Fact]
    public void Assembler_joins_fragments_of_one_substream()
    {
        var data = Synthetic.Spu(Pattern(200, 30), 0, 0, new byte[] { 0, 1, 2, 3 }, new byte[] { 0, 15, 15, 15 });
        var asm = new SpuAssembler();
        var half = data.Length / 2;
        Assert.Null(asm.Push(0x20, 1000, data.AsSpan(0, half)));
        Assert.Null(asm.Push(0x21, 50, new byte[] { 0, 16, 0, 0 })); // other stream, incomplete
        var done = asm.Push(0x20, null, data.AsSpan(half));
        Assert.NotNull(done);
        Assert.Equal(0x20, done!.Value.Substream);
        Assert.Equal(1000L, done.Value.Pts);
        Assert.Equal(data, done.Value.Data);
    }
}

public class PsDemuxTests
{
    [Fact]
    public void Splits_pack_into_pes_with_pts_and_substream()
    {
        var s = new byte[2048];
        new byte[] { 0, 0, 1, 0xBA, 0x44, 0, 4, 0, 4, 1, 1, 0x89, 0xC3, 0xF8 }.CopyTo(s, 0);
        // private stream 1 PES with PTS 90000, substream 0x20, payload 1 2 3
        var pts = 90000L;
        var pesLen = 3 + 5 + 1 + 3;
        new byte[] { 0, 0, 1, 0xBD, 0, (byte)pesLen, 0x81, 0x80, 5,
            (byte)(0x21 | ((pts >> 29) & 0x0E)), (byte)(pts >> 22), (byte)(0x01 | ((pts >> 14) & 0xFE)), (byte)(pts >> 7), (byte)(0x01 | ((pts << 1) & 0xFE)),
            0x20, 1, 2, 3 }.CopyTo(s, 14);
        var at = 14 + 6 + pesLen;
        var padLen = 2048 - at - 6;
        new byte[] { 0, 0, 1, 0xBE, (byte)(padLen >> 8), (byte)padLen }.CopyTo(s, at);
        var pes = PsDemuxer.ReadPack(s).ToList();
        Assert.Equal(2, pes.Count);
        Assert.Equal(0xBD, pes[0].StreamId);
        Assert.Equal(0x20, pes[0].Substream);
        Assert.Equal(90000L, pes[0].Pts);
        Assert.Equal(new byte[] { 1, 2, 3 }, pes[0].Payload.ToArray());
        Assert.Equal(0xBE, pes[1].StreamId);
    }

    [Fact]
    public void Garbage_sectors_yield_nothing_and_do_not_throw()
    {
        var rng = new Random(3);
        var s = new byte[2048];
        for (var i = 0; i < 2000; i++)
        {
            rng.NextBytes(s);
            s[0] = 0; s[1] = 0; s[2] = 1; s[3] = 0xBA; s[4] = 0x44;
            _ = PsDemuxer.ReadPack(s).ToList();
        }
    }
}
