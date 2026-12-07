// SPDX-License-Identifier: GPL-2.0-or-later
// NAV pack (PCI + DSI) parser. Layout follows libdvdread's nav_types.h / nav_read.c.
using System.Buffers.Binary;

namespace DvdMenus.Format.Nav;

public sealed record Button(int ColorNumber, int X0, int Y0, int X1, int Y1, bool AutoAction, int Up, int Down, int Left,
    int Right, byte[] Command);

public sealed class Highlight
{
    /// <summary>hli_ss low 2 bits: 0 none, 1 new, 2 same as before, 3 same except commands.</summary>
    public int Status { get; init; }
    public uint StartPtm { get; init; }
    public uint EndPtm { get; init; }
    public uint ButtonSelectEndPtm { get; init; }
    public int GroupCount { get; init; }
    public int[] GroupDisplayTypes { get; init; } = new int[3];
    public int ButtonOffset { get; init; }
    public int ButtonCount { get; init; }
    public int NumericSelectCount { get; init; }
    public int ForcedSelect { get; init; }
    public int ForcedActivate { get; init; }
    /// <summary>[color number - 1, 0 = select / 1 = action]; high 16 bits palette nibbles, low 16 bits contrast nibbles.</summary>
    public uint[,] Colors { get; init; } = new uint[3, 2];
    /// <summary>Raw btnit entries 0..ButtonCount-1 (with button groups, entries are laid out per group as on the disc).</summary>
    public IReadOnlyList<Button> Buttons { get; init; } = Array.Empty<Button>();
    /// <summary>All 36 btnit entries, for discs with button groups.</summary>
    public IReadOnlyList<Button> AllButtons { get; init; } = Array.Empty<Button>();

    /// <summary>
    /// Buttons for a display mode ("normal", "wide", "letterbox", "panscan"). With one group, all buttons. With 2 or 3
    /// groups (36/18/12 entries each), the first group whose display type matches (0 = 4:3, bit 0 wide, bit 1
    /// letterbox, bit 2 pan-scan), else group 1.
    /// </summary>
    public IReadOnlyList<Button> ButtonsFor(string mode)
    {
        if (GroupCount <= 1 || AllButtons.Count < 36) return Buttons;
        var per = 36 / GroupCount;
        var g = 0;
        for (var i = 0; i < GroupCount; i++)
        {
            var t = GroupDisplayTypes[i];
            var ok = mode switch { "wide" => (t & 1) != 0, "letterbox" => (t & 2) != 0, "panscan" => (t & 4) != 0, _ => t == 0 };
            if (ok) { g = i; break; }
        }
        return AllButtons.Skip(g * per).Take(Math.Min(ButtonCount, per)).ToList();
    }
}

public sealed class Pci
{
    public uint Lbn { get; init; }
    public int VobuCategory { get; init; }
    public uint UserOpsMask { get; init; }
    public uint VobuStartPtm { get; init; }
    public uint VobuEndPtm { get; init; }
    public uint VobuSeqEndPtm { get; init; }
    public Highlight Highlight { get; init; } = new();
}

public sealed class Dsi
{
    public uint Scr { get; init; }
    public uint Lbn { get; init; }
    public uint VobuEndAddress { get; init; }
    public int VobId { get; init; }
    public int CellId { get; init; }
    public uint NextVobu { get; init; }
    public uint PrevVobu { get; init; }
}

public readonly record struct NavPack(Pci Pci, Dsi Dsi)
{
    /// <summary>True when the 2048-byte sector is a DVD NAV pack (pack header, system header, PCI, DSI at fixed offsets).</summary>
    public static bool IsNav(ReadOnlySpan<byte> s) =>
        s.Length >= 2048
        && s[0] == 0 && s[1] == 0 && s[2] == 1 && s[3] == 0xBA
        && s[14] == 0 && s[15] == 0 && s[16] == 1 && s[17] == 0xBB
        && s[38] == 0 && s[39] == 0 && s[40] == 1 && s[41] == 0xBF && s[44] == 0x00
        && s[1024] == 0 && s[1025] == 0 && s[1026] == 1 && s[1027] == 0xBF && s[1030] == 0x01;

    public static bool TryParse(ReadOnlySpan<byte> s, out NavPack nav)
    {
        nav = default;
        if (!IsNav(s)) return false;
        var p = s.Slice(45, 979);
        var d = s.Slice(1031, 1017);
        static uint U32(ReadOnlySpan<byte> b, int at) => BinaryPrimitives.ReadUInt32BigEndian(b[at..]);

        var buttons = new List<Button>();
        var h = p[96..];
        var count = Math.Min(h[17] & 0x3F, 36);
        for (var i = 0; i < 36; i++)
        {
            var b = h.Slice(46 + i * 18, 18);
            ulong v = 0;
            for (var k = 0; k < 6; k++) v = (v << 8) | b[k];
            buttons.Add(new Button((int)(v >> 46) & 3, (int)(v >> 36) & 0x3FF, (int)(v >> 12) & 0x3FF, (int)(v >> 24) & 0x3FF,
                (int)v & 0x3FF, ((v >> 22) & 3) == 1, b[6] & 0x3F, b[7] & 0x3F, b[8] & 0x3F, b[9] & 0x3F, b.Slice(10, 8).ToArray()));
        }
        var colors = new uint[3, 2];
        for (var g = 0; g < 3; g++)
            for (var m = 0; m < 2; m++)
                colors[g, m] = U32(h, 22 + (g * 2 + m) * 4);
        var hli = new Highlight
        {
            Status = BinaryPrimitives.ReadUInt16BigEndian(h) & 3,
            StartPtm = U32(h, 2),
            EndPtm = U32(h, 6),
            ButtonSelectEndPtm = U32(h, 10),
            GroupCount = (h[14] >> 4) & 3,
            GroupDisplayTypes = new[] { h[14] & 7, (h[15] >> 4) & 7, h[15] & 7 },
            ButtonOffset = h[16],
            ButtonCount = count,
            NumericSelectCount = h[18] & 0x3F,
            ForcedSelect = h[20] & 0x3F,
            ForcedActivate = h[21] & 0x3F,
            Colors = colors,
            Buttons = buttons.Take(count).ToList(),
            AllButtons = buttons,
        };
        var pci = new Pci
        {
            Lbn = U32(p, 0),
            VobuCategory = BinaryPrimitives.ReadUInt16BigEndian(p[4..]),
            UserOpsMask = U32(p, 8),
            VobuStartPtm = U32(p, 12),
            VobuEndPtm = U32(p, 16),
            VobuSeqEndPtm = U32(p, 20),
            Highlight = hli,
        };
        // dsi_gi 32 bytes, sml_pbi 148, sml_agli 54, then vobu_sri: next_video, fwda[19], next_vobu, prev_vobu
        var sri = 32 + 148 + 54;
        var dsi = new Dsi
        {
            Scr = U32(d, 0),
            Lbn = U32(d, 4),
            VobuEndAddress = U32(d, 8),
            VobId = BinaryPrimitives.ReadUInt16BigEndian(d[24..]),
            CellId = d[27],
            NextVobu = U32(d, sri + 4 + 19 * 4),
            PrevVobu = U32(d, sri + 4 + 19 * 4 + 4),
        };
        nav = new NavPack(pci, dsi);
        return true;
    }
}
