using System.Buffers.Binary;
using System.Text;

namespace DvdMenus.Format.Tests;

/// <summary>Builds synthetic DVD structures byte by byte (no disc data needed).</summary>
internal sealed class Buf
{
    private readonly List<byte> _b = new();
    public int Pos => _b.Count;
    public Buf U8(int v) { _b.Add((byte)v); return this; }
    public Buf U16(int v) { _b.Add((byte)(v >> 8)); _b.Add((byte)v); return this; }
    public Buf U32(uint v) { U16((int)(v >> 16)); U16((int)(v & 0xFFFF)); return this; }
    public Buf Bytes(params byte[] b) { _b.AddRange(b); return this; }
    public Buf Zero(int n) { for (var i = 0; i < n; i++) _b.Add(0); return this; }
    public Buf Ascii(string s) { _b.AddRange(Encoding.ASCII.GetBytes(s)); return this; }
    public Buf PadTo(int n) { while (_b.Count < n) _b.Add(0); return this; }
    public void Set16(int at, int v) { _b[at] = (byte)(v >> 8); _b[at + 1] = (byte)v; }
    public void Set32(int at, uint v) { Set16(at, (int)(v >> 16)); Set16(at + 2, (int)(v & 0xFFFF)); }
    public byte[] ToArray() => _b.ToArray();
}

internal sealed record SynCell(int Seconds, int Still = 0, int CellCmd = 0, uint First = 0, uint Last = 0);

internal sealed record SynPgc(SynCell[] Cells, int[] ProgramMap, byte[][]? Pre = null, byte[][]? Post = null,
    byte[][]? CellCmds = null, int Still = 0, ushort[]? Audio = null, uint[]? Subp = null, uint[]? Palette = null);

internal static class Synthetic
{
    public static byte Bcd(int v) => (byte)(((v / 10) << 4) | (v % 10));

    /// <summary>dvd_time_t, NTSC (29.97 -> frame rate bits 11).</summary>
    public static byte[] Time(int seconds, int frames = 0, bool pal = false) =>
        new[] { Bcd(seconds / 3600), Bcd(seconds / 60 % 60), Bcd(seconds % 60), (byte)((pal ? 0x40 : 0xC0) | Bcd(frames)) };

    public static byte[] Pgc(SynPgc p)
    {
        var b = new Buf();
        b.U16(0).U8(p.ProgramMap.Length).U8(p.Cells.Length);
        b.Bytes(Time(p.Cells.Sum(c => c.Seconds)));
        b.U32(0); // prohibited ops
        for (var i = 0; i < 8; i++) b.U16(p.Audio is not null && i < p.Audio.Length ? p.Audio[i] : 0);
        for (var i = 0; i < 32; i++) b.U32(p.Subp is not null && i < p.Subp.Length ? p.Subp[i] : 0);
        b.U16(0).U16(0).U16(0); // next prev goup
        b.U8(0).U8(p.Still);
        for (var i = 0; i < 16; i++) b.U32(p.Palette is not null ? p.Palette[i] : 0x00108080u + (uint)(i << 16));
        var offsetsAt = b.Pos;
        b.U16(0).U16(0).U16(0).U16(0);
        // command table
        var pre = p.Pre ?? Array.Empty<byte[]>();
        var post = p.Post ?? Array.Empty<byte[]>();
        var cell = p.CellCmds ?? Array.Empty<byte[]>();
        var cmdAt = b.Pos;
        b.U16(pre.Length).U16(post.Length).U16(cell.Length).U16(8 + 8 * (pre.Length + post.Length + cell.Length) - 1);
        foreach (var c in pre.Concat(post).Concat(cell)) b.Bytes(c);
        var mapAt = b.Pos;
        foreach (var m in p.ProgramMap) b.U8(m);
        if (b.Pos % 2 == 1) b.U8(0);
        var playAt = b.Pos;
        uint sector = 0;
        foreach (var c in p.Cells)
        {
            var first = c.First != 0 || c.Last != 0 ? c.First : sector;
            var last = c.First != 0 || c.Last != 0 ? c.Last : sector + 99;
            sector = last + 1;
            b.U8(0).U8(0).U8(c.Still).U8(c.CellCmd).Bytes(Time(c.Seconds)).U32(first).U32(first).U32(last - 9).U32(last);
        }
        var posAt = b.Pos;
        for (var i = 0; i < p.Cells.Length; i++) b.U16(1).U8(0).U8(i + 1);
        b.Set16(offsetsAt, cmdAt);
        b.Set16(offsetsAt + 2, mapAt);
        b.Set16(offsetsAt + 4, playAt);
        b.Set16(offsetsAt + 6, posAt);
        return b.ToArray();
    }

    /// <summary>PGCIT: list of (entry id, pgc bytes).</summary>
    public static byte[] Pgcit(IReadOnlyList<(int Entry, byte[] Pgc)> pgcs)
    {
        var b = new Buf();
        b.U16(pgcs.Count).U16(0).U32(0);
        var srpAt = b.Pos;
        foreach (var _ in pgcs) b.U8(0).U8(0).U16(0).U32(0);
        for (var i = 0; i < pgcs.Count; i++)
        {
            var at = b.Pos;
            b.Bytes(pgcs[i].Pgc);
            var s = srpAt + i * 8;
            var arr = b;
            arr.Set16(s, pgcs[i].Entry << 8);
            arr.Set32(s + 4, (uint)at);
        }
        b.Set32(4, (uint)(b.Pos - 1));
        return b.ToArray();
    }

    /// <summary>PGCI_UT with language units, each holding a PGCIT.</summary>
    public static byte[] PgciUt(IReadOnlyList<(string Lang, byte[] Pgcit)> lus)
    {
        var b = new Buf();
        b.U16(lus.Count).U16(0).U32(0);
        var luAt = b.Pos;
        foreach (var _ in lus) b.Zero(8);
        for (var i = 0; i < lus.Count; i++)
        {
            var at = b.Pos;
            b.Bytes(lus[i].Pgcit);
            var s = luAt + i * 8;
            b.Set16(s, (lus[i].Lang[0] << 8) | lus[i].Lang[1]);
            b.Set32(s + 4, (uint)at);
        }
        b.Set32(4, (uint)(b.Pos - 1));
        return b.ToArray();
    }

    private static void PutSector(byte[] ifo, int sector, byte[] data) =>
        Array.Copy(data, 0, ifo, sector * 2048, data.Length);

    public static byte[] Vmg(byte[] firstPlay, (int Vts, int VtsTtn, int Parts, int Angles)[] titles, byte[]? menuUt,
        int titleSets = 1)
    {
        var ifo = new byte[2048 * 8];
        var h = new Buf().Ascii("DVDVIDEO-VMG").U32(100).Zero(12).U32(7).U8(0).U8(0x11).U32(0).U16(1).U16(1).U8(0).Zero(19)
            .U16(titleSets).Ascii(new string(' ', 32)).Zero(8).Zero(24).U32((uint)(ifo.Length - 1)).U32(1024);
        h.PadTo(192).U32(menuUt is null ? 0u : 7u).U32(2).U32(menuUt is null ? 0u : 3u);
        h.PadTo(256).U8(0x00).U8(0x00).U8(0).U8(1); // video attr NTSC 4:3; 1 audio
        var bytes = h.ToArray();
        Array.Copy(bytes, ifo, bytes.Length);
        Array.Copy(firstPlay, 0, ifo, 1024, firstPlay.Length);
        var tt = new Buf().U16(titles.Length).U16(0).U32((uint)(8 + 12 * titles.Length - 1));
        foreach (var t in titles) tt.U8(0).U8(t.Angles).U16(t.Parts).U16(0).U8(t.Vts).U8(t.VtsTtn).U32(0);
        PutSector(ifo, 2, tt.ToArray());
        if (menuUt is not null) PutSector(ifo, 3, menuUt);
        return ifo;
    }

    public static byte[] Vts(byte[] pgcit, int[][] ptts, byte[]? menuUt, bool wide = false,
        (string Lang, int Format, int Channels)[]? audio = null, (string Lang, int CodeExt)[]? subp = null)
    {
        var ifo = new byte[2048 * 10];
        var h = new Buf().Ascii("DVDVIDEO-VTS").U32(1000).Zero(12).U32(9).U8(0).U8(0x11).U32(0);
        h.PadTo(128).U32((uint)(ifo.Length - 1));
        h.PadTo(192).U32(menuUt is null ? 0u : 10u).U32(20).U32(2).U32(3).U32(menuUt is null ? 0u : 4u);
        h.PadTo(256).U8(0x00).U8(0x00);
        h.PadTo(512).U8(wide ? 0x0C : 0x00).U8(0x00).U8(0);
        audio ??= new[] { ("en", 0, 2) };
        h.U8(audio.Length);
        for (var i = 0; i < 8; i++)
        {
            if (i < audio.Length)
            {
                var a = audio[i];
                h.U8((a.Format << 5) | 0x04).U8(a.Channels - 1).U8(a.Lang[0]).U8(a.Lang[1]).U8(0).U8(1).U8(0).U8(0);
            }
            else h.Zero(8);
        }
        h.PadTo(597);
        subp ??= Array.Empty<(string, int)>();
        h.U8(subp.Length);
        for (var i = 0; i < 32; i++)
        {
            if (i < subp.Length) h.U8(0x01).U8(0).U8(subp[i].Lang[0]).U8(subp[i].Lang[1]).U8(0).U8(subp[i].CodeExt);
            else h.Zero(6);
        }
        var bytes = h.ToArray();
        Array.Copy(bytes, ifo, bytes.Length);
        // PTT_SRPT at sector 2
        var p = new Buf().U16(ptts.Length).U16(0).U32(0);
        var offAt = p.Pos;
        foreach (var _ in ptts) p.U32(0);
        for (var t = 0; t < ptts.Length; t++)
        {
            p.Set32(offAt + t * 4, (uint)p.Pos);
            for (var i = 0; i < ptts[t].Length; i += 2) p.U16(ptts[t][i]).U16(ptts[t][i + 1]);
        }
        p.Set32(4, (uint)(p.Pos - 1));
        PutSector(ifo, 2, p.ToArray());
        PutSector(ifo, 3, pgcit);
        if (menuUt is not null) PutSector(ifo, 4, menuUt);
        return ifo;
    }

    /// <summary>A 2048-byte NAV pack (pack header, system header, PCI, DSI) with chosen fields.</summary>
    public static byte[] NavPack(uint lbn, uint sPtm, uint ePtm, int buttons = 0, uint hliSPtm = 0,
        (int X0, int Y0, int X1, int Y1, int Up, int Down, int Left, int Right, int Coln, int Auto)[]? btn = null,
        uint[,]? colit = null, int vobId = 1, int cellId = 1)
    {
        var s = new byte[2048];
        new byte[] { 0, 0, 1, 0xBA, 0x44, 0, 4, 0, 4, 1, 1, 0x89, 0xC3, 0xF8 }.CopyTo(s, 0);
        new byte[] { 0, 0, 1, 0xBB, 0, 0x12 }.CopyTo(s, 14);
        new byte[] { 0, 0, 1, 0xBF, 0x03, 0xD4, 0x00 }.CopyTo(s, 38);
        new byte[] { 0, 0, 1, 0xBF, 0x03, 0xFA, 0x01 }.CopyTo(s, 1024);
        var pci = s.AsSpan(45);
        BinaryPrimitives.WriteUInt32BigEndian(pci, lbn);
        BinaryPrimitives.WriteUInt32BigEndian(pci[12..], sPtm);
        BinaryPrimitives.WriteUInt32BigEndian(pci[16..], ePtm);
        if (buttons > 0)
        {
            BinaryPrimitives.WriteUInt16BigEndian(pci[96..], 1);
            BinaryPrimitives.WriteUInt32BigEndian(pci[98..], hliSPtm);
            BinaryPrimitives.WriteUInt32BigEndian(pci[102..], ePtm);
            BinaryPrimitives.WriteUInt32BigEndian(pci[106..], ePtm);
            pci[110] = 0x10; // 1 group, display type 0
            pci[113] = (byte)buttons;
            pci[114] = (byte)buttons;
            pci[116] = 1;
            for (var g = 0; g < 3; g++)
                for (var m = 0; m < 2; m++)
                    BinaryPrimitives.WriteUInt32BigEndian(pci[(118 + (g * 2 + m) * 4)..], colit?[g, m] ?? 0u);
            for (var i = 0; i < buttons && btn is not null; i++)
            {
                var b = btn[i];
                ulong v = ((ulong)b.Coln << 46) | ((ulong)b.X0 << 36) | ((ulong)b.X1 << 24) | ((ulong)b.Auto << 22)
                          | ((ulong)b.Y0 << 12) | (ulong)b.Y1;
                var at = 142 + i * 18;
                for (var k = 0; k < 6; k++) pci[at + k] = (byte)(v >> (40 - 8 * k));
                pci[at + 6] = (byte)b.Up;
                pci[at + 7] = (byte)b.Down;
                pci[at + 8] = (byte)b.Left;
                pci[at + 9] = (byte)b.Right;
                pci[at + 10] = 0x30; // a command byte, just to see it copied
            }
        }
        var dsi = s.AsSpan(1031);
        BinaryPrimitives.WriteUInt32BigEndian(dsi[4..], lbn);
        BinaryPrimitives.WriteUInt32BigEndian(dsi[8..], 15);
        BinaryPrimitives.WriteUInt16BigEndian(dsi[24..], (ushort)vobId);
        dsi[27] = (byte)cellId;
        return s;
    }

    /// <summary>Encodes 2-bit pixels with the DVD subpicture run-length code (reference encoder for tests).</summary>
    public static byte[] RleField(byte[,] px, int firstRow)
    {
        var nib = new List<int>();
        var h = px.GetLength(0);
        var w = px.GetLength(1);
        for (var y = firstRow; y < h; y += 2)
        {
            var x = 0;
            while (x < w)
            {
                var c = px[y, x];
                var n = 1;
                while (x + n < w && px[y, x + n] == c && n < 255) n++;
                var toEnd = x + n == w;
                int code;
                if (toEnd && n > 3) { nib.AddRange(new[] { 0, 0, 0, c }); x += n; continue; }
                if (n < 4) { code = (n << 2) | c; nib.Add(code); }
                else if (n < 16) { code = (n << 2) | c; nib.Add(code >> 4); nib.Add(code & 15); }
                else if (n < 64) { code = (n << 2) | c; nib.Add(0); nib.Add(code >> 4); nib.Add(code & 15); }
                else { code = (n << 2) | c; nib.Add(0); nib.Add(code >> 8); nib.Add((code >> 4) & 15); nib.Add(code & 15); }
                x += n;
            }
            if (nib.Count % 2 == 1) nib.Add(0);
        }
        var bytes = new byte[nib.Count / 2];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)((nib[2 * i] << 4) | nib[2 * i + 1]);
        return bytes;
    }

    /// <summary>A complete SPU packet: RLE data, one control sequence (colors, contrast, area, offsets, start).</summary>
    public static byte[] Spu(byte[,] px, int x, int y, byte[] colors, byte[] alpha, bool forced = true, int stopDelay = -1)
    {
        var top = RleField(px, 0);
        var bottom = RleField(px, 1);
        var b = new Buf().U16(0).U16(0).Bytes(top).Bytes(bottom);
        var ctrl = b.Pos;
        var w = px.GetLength(1);
        var h = px.GetLength(0);
        var x2 = x + w - 1;
        var y2 = y + h - 1;
        b.U16(0);
        var nextAt = b.Pos;
        b.U16(0).U8(forced ? 0x00 : 0x01);
        b.U8(0x03).U8((colors[3] << 4) | colors[2]).U8((colors[1] << 4) | colors[0]);
        b.U8(0x04).U8((alpha[3] << 4) | alpha[2]).U8((alpha[1] << 4) | alpha[0]);
        b.U8(0x05).U8(x >> 4).U8(((x & 15) << 4) | (x2 >> 8)).U8(x2 & 0xFF).U8(y >> 4).U8(((y & 15) << 4) | (y2 >> 8)).U8(y2 & 0xFF);
        b.U8(0x06).U16(4).U16(4 + top.Length);
        b.U8(0xFF);
        if (stopDelay >= 0)
        {
            var s2 = b.Pos;
            b.Set16(nextAt, s2);
            b.U16(stopDelay).U16(s2).U8(0x02).U8(0xFF);
        }
        else b.Set16(nextAt, ctrl);
        b.Set16(0, b.Pos);
        b.Set16(2, ctrl);
        return b.ToArray();
    }

    public static string? TestDiscs => Environment.GetEnvironmentVariable("DVDMENUS_TESTDISCS");
}
