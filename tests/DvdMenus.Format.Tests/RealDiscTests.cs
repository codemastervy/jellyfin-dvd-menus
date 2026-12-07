using DvdMenus.Format.Ifo;
using DvdMenus.Format.Mpeg;
using DvdMenus.Format.Nav;
using DvdMenus.Format.Sidecar;
using DvdMenus.Format.Spu;
using Xunit;

namespace DvdMenus.Format.Tests;

/// <summary>Runs against the dvdauthor test discs (tests/testdiscs/build.py). Skipped when DVDMENUS_TESTDISCS is unset.</summary>
public class RealDiscTests
{
    private static string? Disc(string name)
    {
        var root = Synthetic.TestDiscs;
        if (root is null) return null;
        var p = Path.Combine(root, name, "VIDEO_TS");
        // when the variable is set the disc must exist, so CI cannot silently skip
        return Directory.Exists(p) ? p : throw new DirectoryNotFoundException(p);
    }

    [Fact]
    public void Basic_disc_structure()
    {
        var d = Disc("basic");
        if (d is null) return;
        var vmg = Assert.IsType<VmgIfo>(IfoFile.Parse(File.ReadAllBytes(Path.Combine(d, "VIDEO_TS.IFO"))));
        Assert.Equal(2, vmg.Titles.Count);
        Assert.Equal(3, vmg.Titles[0].Parts);
        Assert.NotNull(vmg.FirstPlay);
        Assert.Single(vmg.MenuUnits);
        Assert.Single(vmg.MenuUnits[0].Pgcs);
        Assert.Equal(3, vmg.MenuUnits[0].Pgcs[0].Pgc.StillTime);

        var vts = Assert.IsType<VtsIfo>(IfoFile.Parse(File.ReadAllBytes(Path.Combine(d, "VTS_01_0.IFO"))));
        Assert.Equal(2, vts.TitlePgcs.Count);
        Assert.Equal(3, vts.TitlePgcs[0].Pgc.Cells.Count);
        Assert.Equal(1, vts.TitlePgcs[0].Pgc.Cells[1].CellCommand);
        Assert.Equal(2, vts.Audio.Count);
        Assert.Equal("en", vts.Audio[0].Language);
        Assert.Equal("de", vts.Audio[1].Language);
        Assert.Equal(VideoStandard.Ntsc, vts.Video.Standard);
        var menus = vts.MenuUnits[0].Pgcs;
        Assert.Equal(3, menus.Count);
        Assert.Contains(menus, m => m.MenuType == MenuType.Root && m.IsEntry);
        Assert.Contains(menus, m => m.MenuType == MenuType.Part && m.IsEntry);
        Assert.Contains(menus, m => m.MenuType == MenuType.Audio && m.IsEntry);
        Assert.Equal(255, menus[0].Pgc.Cells[0].StillTime);
        Assert.Equal(5, menus[2].Pgc.StillTime);
        // title 1 = 9 s in three 3-second cells
        var t1 = vts.TitlePgcs[0].Pgc;
        Assert.InRange(t1.PlaybackTime.Ticks90k, 8L * 90000, 10L * 90000);
        Assert.NotEmpty(vts.TitleCells);
    }

    [Fact]
    public void Menu_vob_has_nav_buttons_and_a_decodable_subpicture()
    {
        var d = Disc("basic");
        if (d is null) return;
        var vob = File.ReadAllBytes(Path.Combine(d, "VTS_01_0.VOB"));
        NavPack? firstWithButtons = null;
        var asm = new SpuAssembler();
        SpuImage? spu = null;
        for (var off = 0; off + 2048 <= vob.Length; off += 2048)
        {
            var sector = vob.AsSpan(off, 2048);
            if (NavPack.TryParse(sector, out var nav))
            {
                if (firstWithButtons is null && nav.Pci.Highlight.ButtonCount > 0) firstWithButtons = nav;
                continue;
            }
            foreach (var pes in PsDemuxer.ReadPack(sector))
            {
                if (pes.StreamId != 0xBD || pes.Substream is < 0x20 or > 0x3F) continue;
                var done = asm.Push(pes.Substream!.Value, pes.Pts, pes.Payload);
                if (done is not null && spu is null) spu = SpuDecoder.Decode(done.Value.Data);
            }
        }
        Assert.NotNull(firstWithButtons);
        var hli = firstWithButtons!.Value.Pci.Highlight;
        Assert.Equal(4, hli.ButtonCount);
        // build.py column(4): x 220..500, y 120 + i*70 .. +50 (spumux may round to even lines)
        var b0 = hli.Buttons[0];
        Assert.InRange(b0.X0, 218, 222);
        Assert.InRange(b0.Y0, 118, 122);
        Assert.InRange(b0.X1, 497, 501);
        Assert.Equal(2, b0.Down);
        Assert.Equal(4, b0.Up);
        Assert.NotNull(spu);
        Assert.True(spu!.Width > 0 && spu.Height > 0);
        Assert.Contains(spu.Pixels, p => p != 0);
    }

    [Fact]
    public void Csharp_skeleton_matches_the_reference_sidecar_from_build_py()
    {
        var d = Disc("basic");
        if (d is null) return;
        var vob = Path.Combine(d, "VTS_01_1.VOB");
        using var f = File.OpenRead(vob);
        var mine = Skeleton.Build(f, f.Length);
        using var z = SidecarArchive.Open(Path.Combine(Synthetic.TestDiscs!, "basic.skel.dvdmenu"));
        Assert.Equal(z.ReadAll("skel/VTS_01_1.SKL"), mine);
        foreach (var e in z.Entries) Assert.True(z.Verify(e.Name), e.Name);
    }
}
