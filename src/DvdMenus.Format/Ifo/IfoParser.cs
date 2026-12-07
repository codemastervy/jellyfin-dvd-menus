// SPDX-License-Identifier: GPL-2.0-or-later
// Defensive IFO parser. Offsets/sizes follow libdvdread (ifo_read.c / ifo_types.h). Every read is
// bounds-checked; anything inconsistent raises IfoFormatException.
using System.Buffers.Binary;

namespace DvdMenus.Format.Ifo;

internal static class IfoParser
{
    private const int Sector = 2048;
    private const int MaxIfoBytes = 64 * 1024 * 1024;
    private const int MaxPgcs = 999;
    private const int MaxCells = 255;
    private const int MaxTitles = 99;
    private const int MaxParts = 999;
    private const int MaxLanguageUnits = 100;
    private const int MaxCellAddresses = 65535;

    private sealed class R
    {
        private readonly byte[] _d;
        public R(byte[] d) => _d = d;
        public int Length => _d.Length;

        public ReadOnlySpan<byte> Span(long at, long len)
        {
            if (at < 0 || len < 0 || at + len > _d.Length) throw new IfoFormatException($"read {len} bytes at {at} outside IFO ({_d.Length} bytes)");
            return _d.AsSpan((int)at, (int)len);
        }

        public byte U8(long at) => Span(at, 1)[0];
        public ushort U16(long at) => BinaryPrimitives.ReadUInt16BigEndian(Span(at, 2));
        public uint U32(long at) => BinaryPrimitives.ReadUInt32BigEndian(Span(at, 4));
    }

    public static IfoFile Parse(byte[] data)
    {
        if (data.Length < Sector) throw new IfoFormatException("IFO shorter than one sector");
        if (data.Length > MaxIfoBytes) throw new IfoFormatException("IFO too large");
        var r = new R(data);
        var id = System.Text.Encoding.ASCII.GetString(r.Span(0, 12));
        try
        {
            return id switch
            {
                "DVDVIDEO-VMG" => ParseVmg(r),
                "DVDVIDEO-VTS" => ParseVts(r),
                _ => throw new IfoFormatException("not a DVD-Video IFO"),
            };
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException or OverflowException or InvalidCastException)
        {
            throw new IfoFormatException("malformed IFO: " + e.Message);
        }
    }

    private static long SectorOffset(R r, uint sector, string what)
    {
        var off = (long)sector * Sector;
        if (sector == 0 || off >= r.Length) throw new IfoFormatException($"{what} sector {sector} outside the IFO");
        return off;
    }

    private static VmgIfo ParseVmg(R r)
    {
        var titleSets = r.U16(62);
        var fpByte = r.U32(132);
        Pgc? fp = null;
        if (fpByte != 0)
        {
            if (fpByte >= r.Length) throw new IfoFormatException("first play PGC outside the IFO");
            fp = ParsePgc(r, fpByte);
        }
        var ttSector = r.U32(196);
        var titles = new List<TitleInfo>();
        if (ttSector != 0)
        {
            var at = SectorOffset(r, ttSector, "TT_SRPT");
            int n = r.U16(at);
            if (n > MaxTitles) throw new IfoFormatException("too many titles");
            for (var i = 0; i < n; i++)
            {
                var t = at + 8 + i * 12;
                titles.Add(new TitleInfo(i + 1, r.U8(t + 1), r.U8(t + 6), r.U16(t + 2), r.U8(t + 7)));
            }
        }
        var (menuAudio, menuSubp) = MenuStreams(r);
        return new VmgIfo
        {
            TitleSetCount = titleSets,
            FirstPlay = fp,
            Titles = titles,
            MenuVideo = VideoAttributes.Parse(r.Span(256, 2)),
            MenuAudio = menuAudio,
            MenuSubpictures = menuSubp,
            MenuUnits = ParsePgciUt(r, r.U32(200)),
            MenuCells = ParseCAdt(r, r.U32(216)),
            MenuVobsSector = r.U32(192),
        };
    }

    private static (List<AudioAttributes>, List<SubpAttributes>) MenuStreams(R r)
    {
        var audio = new List<AudioAttributes>();
        var subp = new List<SubpAttributes>();
        if (r.U8(259) > 0) audio.Add(AudioAttributes.Parse(r.Span(260, 8)));
        if (r.U8(341) > 0) subp.Add(SubpAttributes.Parse(r.Span(342, 6)));
        return (audio, subp);
    }

    private static VtsIfo ParseVts(R r)
    {
        var (menuAudio, menuSubp) = MenuStreams(r);
        int nAudio = r.U8(515);
        if (nAudio > 8) throw new IfoFormatException("more than 8 audio streams");
        var audio = new List<AudioAttributes>();
        for (var i = 0; i < nAudio; i++) audio.Add(AudioAttributes.Parse(r.Span(516 + i * 8, 8)));
        int nSubp = r.U8(597);
        if (nSubp > 32) throw new IfoFormatException("more than 32 subpicture streams");
        var subp = new List<SubpAttributes>();
        for (var i = 0; i < nSubp; i++) subp.Add(SubpAttributes.Parse(r.Span(598 + i * 6, 6)));

        var parts = new List<IReadOnlyList<PartInfo>>();
        var pttSector = r.U32(200);
        if (pttSector != 0)
        {
            var at = SectorOffset(r, pttSector, "VTS_PTT_SRPT");
            int n = r.U16(at);
            if (n > MaxTitles) throw new IfoFormatException("too many VTS titles");
            var last = r.U32(at + 4);
            var end = at + last + 1;
            if (end > r.Length) throw new IfoFormatException("PTT table outside the IFO");
            var offs = new long[n];
            for (var i = 0; i < n; i++) offs[i] = at + r.U32(at + 8 + i * 4);
            for (var i = 0; i < n; i++)
            {
                var s = offs[i];
                var e = i + 1 < n ? offs[i + 1] : end;
                if (s < at + 8 || e < s || e > end) throw new IfoFormatException("bad PTT offsets");
                var count = (e - s) / 4;
                if (count > MaxParts) throw new IfoFormatException("too many parts");
                var list = new List<PartInfo>();
                for (var k = 0; k < count; k++) list.Add(new PartInfo(r.U16(s + k * 4), r.U16(s + k * 4 + 2)));
                parts.Add(list);
            }
        }
        var pgcitSector = r.U32(204);
        var titlePgcs = pgcitSector != 0 ? ParsePgcit(r, SectorOffset(r, pgcitSector, "VTS_PGCIT")) : new List<PgcEntry>();
        return new VtsIfo
        {
            MenuVideo = VideoAttributes.Parse(r.Span(256, 2)),
            MenuAudio = menuAudio,
            MenuSubpictures = menuSubp,
            Video = VideoAttributes.Parse(r.Span(512, 2)),
            Audio = audio,
            Subpictures = subp,
            Parts = parts,
            TitlePgcs = titlePgcs,
            MenuUnits = ParsePgciUt(r, r.U32(208)),
            MenuCells = ParseCAdt(r, r.U32(216)),
            TitleCells = ParseCAdt(r, r.U32(224)),
            MenuVobsSector = r.U32(192),
            TitleVobsSector = r.U32(196),
        };
    }

    private static List<MenuLanguageUnit> ParsePgciUt(R r, uint sector)
    {
        var lus = new List<MenuLanguageUnit>();
        if (sector == 0) return lus;
        var at = SectorOffset(r, sector, "PGCI_UT");
        int n = r.U16(at);
        if (n > MaxLanguageUnits) throw new IfoFormatException("too many menu language units");
        for (var i = 0; i < n; i++)
        {
            var e = at + 8 + i * 8;
            var lang = AudioAttributes.Lang(r.U8(e), r.U8(e + 1));
            var exists = r.U8(e + 3);
            var start = r.U32(e + 4);
            lus.Add(new MenuLanguageUnit(lang, exists, ParsePgcit(r, at + start)));
        }
        return lus;
    }

    private static List<PgcEntry> ParsePgcit(R r, long at)
    {
        int n = r.U16(at);
        if (n > MaxPgcs) throw new IfoFormatException("too many PGCs");
        var list = new List<PgcEntry>(n);
        for (var i = 0; i < n; i++)
        {
            var s = at + 8 + i * 8;
            var entry = r.U8(s);
            var start = r.U32(s + 4);
            if (start < 8) throw new IfoFormatException("PGC overlaps its table");
            list.Add(new PgcEntry(i + 1, entry, ParsePgc(r, at + start)));
        }
        return list;
    }

    private static Pgc ParsePgc(R r, long at)
    {
        r.Span(at, 236);
        int programs = r.U8(at + 2);
        int cells = r.U8(at + 3);
        if (cells > MaxCells || programs > cells && cells > 0) throw new IfoFormatException("bad PGC program/cell counts");
        var audio = new ushort[8];
        for (var i = 0; i < 8; i++) audio[i] = r.U16(at + 12 + i * 2);
        var subp = new uint[32];
        for (var i = 0; i < 32; i++) subp[i] = r.U32(at + 28 + i * 4);
        var palette = new uint[16];
        for (var i = 0; i < 16; i++) palette[i] = r.U32(at + 164 + i * 4);
        int cmdOff = r.U16(at + 228), mapOff = r.U16(at + 230), playOff = r.U16(at + 232), posOff = r.U16(at + 234);

        List<byte[]> pre = new(), post = new(), cellCmds = new();
        if (cmdOff != 0)
        {
            var c = at + cmdOff;
            int nPre = r.U16(c), nPost = r.U16(c + 2), nCell = r.U16(c + 4);
            if (nPre + nPost + nCell > 128) throw new IfoFormatException("more than 128 PGC commands");
            var p = c + 8;
            for (var i = 0; i < nPre; i++, p += 8) pre.Add(r.Span(p, 8).ToArray());
            for (var i = 0; i < nPost; i++, p += 8) post.Add(r.Span(p, 8).ToArray());
            for (var i = 0; i < nCell; i++, p += 8) cellCmds.Add(r.Span(p, 8).ToArray());
        }
        var map = new int[programs];
        if (programs > 0)
        {
            if (mapOff == 0) throw new IfoFormatException("programs without a program map");
            for (var i = 0; i < programs; i++)
            {
                map[i] = r.U8(at + mapOff + i);
                if (map[i] < 1 || map[i] > cells) throw new IfoFormatException("program map points outside the cells");
            }
        }
        var playback = new List<CellPlayback>(cells);
        var positions = new List<CellPosition>(cells);
        if (cells > 0)
        {
            if (playOff == 0 || posOff == 0) throw new IfoFormatException("cells without playback/position tables");
            for (var i = 0; i < cells; i++)
            {
                var c = at + playOff + i * 24;
                var b0 = r.U8(c);
                var b1 = r.U8(c + 1);
                playback.Add(new CellPlayback(b0 >> 6, (b0 >> 4) & 3, (b0 & 8) != 0, (b0 & 4) != 0, (b0 & 2) != 0, (b0 & 1) != 0,
                    (b1 & 0x40) != 0, r.U8(c + 2), r.U8(c + 3), DvdTime.Parse(r.Span(c + 4, 4)), r.U32(c + 8), r.U32(c + 12),
                    r.U32(c + 16), r.U32(c + 20)));
                var q = at + posOff + i * 4;
                positions.Add(new CellPosition(r.U16(q), r.U8(q + 3)));
            }
        }
        return new Pgc
        {
            ProgramCount = programs,
            PlaybackTime = DvdTime.Parse(r.Span(at + 4, 4)),
            ProhibitedOps = r.U32(at + 8),
            AudioControl = audio,
            SubpControl = subp,
            NextPgc = r.U16(at + 156),
            PrevPgc = r.U16(at + 158),
            GoUpPgc = r.U16(at + 160),
            PlaybackMode = r.U8(at + 162),
            StillTime = r.U8(at + 163),
            Palette = palette,
            PreCommands = pre,
            PostCommands = post,
            CellCommands = cellCmds,
            ProgramMap = map,
            Cells = playback,
            CellPositions = positions,
        };
    }

    private static List<CellAddress> ParseCAdt(R r, uint sector)
    {
        var list = new List<CellAddress>();
        if (sector == 0) return list;
        var at = SectorOffset(r, sector, "C_ADT");
        var last = r.U32(at + 4);
        var count = (last + 1 - 8) / 12;
        if (last < 7 || count > MaxCellAddresses) throw new IfoFormatException("bad C_ADT size");
        for (var i = 0; i < count; i++)
        {
            var e = at + 8 + i * 12;
            list.Add(new CellAddress(r.U16(e), r.U8(e + 2), r.U32(e + 4), r.U32(e + 8)));
        }
        return list;
    }
}
