using DvdMenus.Format.Ifo;
using Xunit;

namespace DvdMenus.Format.Tests;

public class IfoTests
{
    private static readonly byte[] JumpTitle1 = { 0x30, 0x02, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00 };

    [Fact]
    public void DvdTime_decodes_bcd_and_rate()
    {
        var ntsc = DvdTime.Parse(Synthetic.Time(3723, 15));
        Assert.Equal(1, ntsc.Hours);
        Assert.Equal(2, ntsc.Minutes);
        Assert.Equal(3, ntsc.Seconds);
        Assert.Equal(15, ntsc.Frames);
        Assert.False(ntsc.IsPal);
        // 3723 s + 15 frames at 30000/1001
        Assert.Equal(3723L * 90000 + 15L * 3003, ntsc.Ticks90k);
        var pal = DvdTime.Parse(Synthetic.Time(10, 5, pal: true));
        Assert.True(pal.IsPal);
        Assert.Equal(10L * 90000 + 5L * 3600, pal.Ticks90k);
    }

    [Fact]
    public void Vmg_parses_first_play_titles_and_menus()
    {
        var fp = Synthetic.Pgc(new SynPgc(Array.Empty<SynCell>(), Array.Empty<int>(), Post: new[] { JumpTitle1 }));
        var menuPgc = Synthetic.Pgc(new SynPgc(new[] { new SynCell(3, Still: 255) }, new[] { 1 }));
        var ut = Synthetic.PgciUt(new[] { ("en", Synthetic.Pgcit(new[] { (0x82, menuPgc) })),
                                          ("de", Synthetic.Pgcit(new[] { (0x82, menuPgc) })) });
        var ifo = IfoFile.Parse(Synthetic.Vmg(fp, new[] { (1, 1, 3, 1), (1, 2, 1, 2) }, ut));
        var vmg = Assert.IsType<VmgIfo>(ifo);
        Assert.Equal(1, vmg.TitleSetCount);
        Assert.NotNull(vmg.FirstPlay);
        Assert.Single(vmg.FirstPlay!.PostCommands);
        Assert.Equal(JumpTitle1, vmg.FirstPlay.PostCommands[0]);
        Assert.Equal(2, vmg.Titles.Count);
        Assert.Equal(new TitleInfo(1, 1, 1, 3, 1), vmg.Titles[0]);
        Assert.Equal(2, vmg.Titles[1].Angles);
        Assert.Equal(2, vmg.MenuUnits.Count);
        Assert.Equal("en", vmg.MenuUnits[0].Language);
        Assert.Equal("de", vmg.MenuUnits[1].Language);
        var entry = vmg.MenuUnits[0].Pgcs[0];
        Assert.True(entry.IsEntry);
        Assert.Equal(MenuType.Title, entry.MenuType);
        Assert.Equal(255, entry.Pgc.Cells[0].StillTime);
        Assert.Equal(VideoStandard.Ntsc, vmg.MenuVideo.Standard);
    }

    [Fact]
    public void Vts_parses_pgcs_cells_commands_parts_and_attributes()
    {
        var pgc = Synthetic.Pgc(new SynPgc(
            new[] { new SynCell(3), new SynCell(3, CellCmd: 1), new SynCell(3) },
            new[] { 1, 2, 3 },
            Post: new[] { JumpTitle1 }, CellCmds: new[] { new byte[] { 0x71, 0, 0, 2, 0, 5, 0, 0 } },
            Audio: new ushort[] { 0x8000, 0x8100 }, Subp: new uint[] { 0x80000000 | (0u << 24) | (1u << 16) }));
        var extra = Synthetic.Pgc(new SynPgc(new[] { new SynCell(4) }, new[] { 1 }));
        var pgcit = Synthetic.Pgcit(new[] { (0x81, pgc), (0x82, extra) });
        var ifo = IfoFile.Parse(Synthetic.Vts(pgcit, new[] { new[] { 1, 1, 1, 2, 1, 3 }, new[] { 2, 1 } }, null, wide: true,
            audio: new[] { ("en", 0, 6), ("de", 0, 2) }, subp: new[] { ("en", 9) }));
        var vts = Assert.IsType<VtsIfo>(ifo);
        Assert.Equal(2, vts.TitlePgcs.Count);
        Assert.Equal(1, vts.TitlePgcs[0].VtsTitle);
        Assert.Equal(2, vts.TitlePgcs[1].VtsTitle);
        var p = vts.TitlePgcs[0].Pgc;
        Assert.Equal(3, p.Cells.Count);
        Assert.Equal(1, p.Cells[1].CellCommand);
        Assert.Single(p.CellCommands);
        Assert.Equal(new[] { 1, 2, 3 }, p.ProgramMap);
        Assert.Equal(9L * 90000, p.PlaybackTime.Ticks90k);
        Assert.Equal(3L * 90000, p.Cells[0].PlaybackTime.Ticks90k);
        Assert.True(p.AudioAvailable(0));
        Assert.Equal(1, p.AudioStreamNumber(1));
        Assert.Equal(1, p.SubpStreamNumber(0, SubpDisplay.Wide));
        Assert.Equal(3, vts.Parts[0].Count);
        Assert.Equal(new PartInfo(1, 3), vts.Parts[0][2]);
        Assert.Equal(VideoAspect.Wide16x9, vts.Video.Aspect);
        Assert.Equal(2, vts.Audio.Count);
        Assert.Equal("en", vts.Audio[0].Language);
        Assert.Equal(6, vts.Audio[0].Channels);
        Assert.Equal(AudioFormat.Ac3, vts.Audio[0].Format);
        Assert.Single(vts.Subpictures);
        Assert.True(vts.Subpictures[0].Forced);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(2047)]
    public void Truncated_or_garbage_input_throws_format_exception(int length)
    {
        var data = new byte[length];
        Assert.Throws<IfoFormatException>(() => IfoFile.Parse(data));
    }

    [Fact]
    public void Out_of_range_offsets_throw_not_crash()
    {
        var pgcit = Synthetic.Pgcit(new[] { (0x81, Synthetic.Pgc(new SynPgc(new[] { new SynCell(3) }, new[] { 1 }))) });
        var ifo = Synthetic.Vts(pgcit, new[] { new[] { 1, 1 } }, null);
        // point the PGCIT sector far outside the file
        ifo[204] = 0x7F;
        Assert.Throws<IfoFormatException>(() => IfoFile.Parse(ifo));
    }

    [Fact]
    public void Huge_counts_are_rejected()
    {
        var pgcit = Synthetic.Pgcit(new[] { (0x81, Synthetic.Pgc(new SynPgc(new[] { new SynCell(3) }, new[] { 1 }))) });
        pgcit[0] = 0xFF;
        pgcit[1] = 0xFF;
        Assert.Throws<IfoFormatException>(() => IfoFile.Parse(Synthetic.Vts(pgcit, new[] { new[] { 1, 1 } }, null)));
    }

    [Fact]
    public void Random_bytes_never_escape_as_other_exceptions()
    {
        var rng = new Random(1234);
        var pgcit = Synthetic.Pgcit(new[] { (0x81, Synthetic.Pgc(new SynPgc(new[] { new SynCell(3), new SynCell(2) }, new[] { 1, 2 },
            Post: new[] { JumpTitle1 }))) });
        var good = Synthetic.Vts(pgcit, new[] { new[] { 1, 1, 1, 2 } }, null);
        for (var i = 0; i < 3000; i++)
        {
            var b = (byte[])good.Clone();
            for (var k = 0; k < 1 + i % 8; k++) b[rng.Next(b.Length)] = (byte)rng.Next(256);
            try { IfoFile.Parse(b); }
            catch (IfoFormatException) { }
        }
    }
}
