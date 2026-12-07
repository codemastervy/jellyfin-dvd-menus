// SPDX-License-Identifier: GPL-2.0-or-later
// Structure layouts follow libdvdread's ifo_types.h.
namespace DvdMenus.Format.Ifo;

public sealed class IfoFormatException : Exception
{
    public IfoFormatException(string message) : base(message) { }
}

public enum VideoStandard { Ntsc = 0, Pal = 1 }

public enum VideoAspect { Standard4x3 = 0, Wide16x9 = 3, Unknown = -1 }

public enum AudioFormat { Ac3 = 0, Mpeg1 = 2, Mpeg2Ext = 3, Lpcm = 4, Dts = 6, Unknown = -1 }

/// <summary>Menu type from the PGCI_SRP entry id (low nibble).</summary>
public enum MenuType { None = 0, Title = 2, Root = 3, Subpicture = 4, Audio = 5, Angle = 6, Part = 7 }

/// <summary>Which subpicture stream variant a display uses (PGC subp_control).</summary>
public enum SubpDisplay { Standard4x3 = 0, Wide = 1, Letterbox = 2, PanScan = 3 }

/// <summary>BCD play time with frame rate bits.</summary>
public readonly record struct DvdTime(int Hours, int Minutes, int Seconds, int Frames, bool IsPal)
{
    public static DvdTime Parse(ReadOnlySpan<byte> b)
    {
        static int Bcd(byte v) => (v >> 4) * 10 + (v & 0x0F);
        var rate = b[3] >> 6;
        return new DvdTime(Bcd(b[0]), Bcd(b[1]), Bcd(b[2]), Bcd((byte)(b[3] & 0x3F)), rate == 1);
    }

    /// <summary>Duration in 90 kHz ticks (PAL 3600 ticks/frame, NTSC 3003).</summary>
    public long Ticks90k => ((Hours * 3600L) + (Minutes * 60L) + Seconds) * 90000L + Frames * (IsPal ? 3600L : 3003L);
}

public sealed record VideoAttributes(int MpegVersion, VideoStandard Standard, VideoAspect Aspect, int PermittedDisplay,
    bool Letterboxed, int PictureSize)
{
    public static VideoAttributes Parse(ReadOnlySpan<byte> b)
    {
        var aspect = (b[0] >> 2) & 3;
        return new VideoAttributes(b[0] >> 6, (VideoStandard)((b[0] >> 4) & 1),
            aspect == 0 ? VideoAspect.Standard4x3 : aspect == 3 ? VideoAspect.Wide16x9 : VideoAspect.Unknown,
            b[0] & 3, ((b[1] >> 1) & 1) == 1, (b[1] >> 2) & 3);
    }

    public int Height => Standard == VideoStandard.Pal ? 576 : 480;

    /// <summary>Coded width from picture_size (0: 720, 1: 704, 2: 352, 3: 352 half height).</summary>
    public int Width => PictureSize switch { 0 => 720, 1 => 704, _ => 352 };
}

public sealed record AudioAttributes(AudioFormat Format, int Channels, string Language, int CodeExtension, int SampleRateCode)
{
    public static AudioAttributes Parse(ReadOnlySpan<byte> b)
    {
        var fmt = b[0] >> 5;
        var langType = (b[0] >> 2) & 3;
        return new AudioAttributes(Enum.IsDefined(typeof(AudioFormat), fmt) ? (AudioFormat)fmt : AudioFormat.Unknown,
            (b[1] & 7) + 1, langType == 1 ? Lang(b[2], b[3]) : "", b[5], (b[1] >> 4) & 3);
    }

    internal static string Lang(byte a, byte b) =>
        a is >= (byte)'a' and <= (byte)'z' && b is >= (byte)'a' and <= (byte)'z' ? new string(new[] { (char)a, (char)b }) : "";
}

public sealed record SubpAttributes(string Language, int CodeExtension)
{
    public static SubpAttributes Parse(ReadOnlySpan<byte> b) =>
        new((b[0] & 3) == 1 ? AudioAttributes.Lang(b[2], b[3]) : "", b[5]);

    /// <summary>Code extension 9 = forced (from libdvdread's dvd_subp_code_ext_t).</summary>
    public bool Forced => CodeExtension == 9;
}

public sealed record CellPlayback(int BlockMode, int BlockType, bool Seamless, bool Interleaved, bool StcDiscontinuity,
    bool SeamlessAngle, bool VobuStill, int StillTime, int CellCommand, DvdTime PlaybackTime, uint FirstSector,
    uint FirstIlvuEndSector, uint LastVobuStartSector, uint LastSector)
{
    public bool IsAngleBlock => BlockType == 1;
}

public sealed record CellPosition(int VobId, int CellId);

public sealed record CellAddress(int VobId, int CellId, uint StartSector, uint LastSector);

public sealed record PartInfo(int Pgcn, int Pgn);

public sealed record TitleInfo(int Number, int Angles, int TitleSet, int Parts, int VtsTitle);

public sealed class Pgc
{
    public int ProgramCount { get; init; }
    public DvdTime PlaybackTime { get; init; }
    public uint ProhibitedOps { get; init; }
    public ushort[] AudioControl { get; init; } = new ushort[8];
    public uint[] SubpControl { get; init; } = new uint[32];
    public int NextPgc { get; init; }
    public int PrevPgc { get; init; }
    public int GoUpPgc { get; init; }
    public int PlaybackMode { get; init; }
    public int StillTime { get; init; }
    public uint[] Palette { get; init; } = new uint[16];
    public IReadOnlyList<byte[]> PreCommands { get; init; } = Array.Empty<byte[]>();
    public IReadOnlyList<byte[]> PostCommands { get; init; } = Array.Empty<byte[]>();
    public IReadOnlyList<byte[]> CellCommands { get; init; } = Array.Empty<byte[]>();
    /// <summary>Entry cell (1-based) of each program.</summary>
    public int[] ProgramMap { get; init; } = Array.Empty<int>();
    public IReadOnlyList<CellPlayback> Cells { get; init; } = Array.Empty<CellPlayback>();
    public IReadOnlyList<CellPosition> CellPositions { get; init; } = Array.Empty<CellPosition>();

    public bool AudioAvailable(int logical) => logical is >= 0 and < 8 && (AudioControl[logical] & 0x8000) != 0;

    /// <summary>Physical audio stream number for a logical stream (as libdvdnav: bits 8-10).</summary>
    public int AudioStreamNumber(int logical) => (AudioControl[logical] >> 8) & 0x07;

    public bool SubpAvailable(int logical) => logical is >= 0 and < 32 && (SubpControl[logical] & 0x80000000) != 0;

    public int SubpStreamNumber(int logical, SubpDisplay display) => display switch
    {
        SubpDisplay.Standard4x3 => (int)((SubpControl[logical] >> 24) & 0x1F),
        SubpDisplay.Wide => (int)((SubpControl[logical] >> 16) & 0x1F),
        SubpDisplay.Letterbox => (int)((SubpControl[logical] >> 8) & 0x1F),
        _ => (int)(SubpControl[logical] & 0x1F),
    };

    /// <summary>Start of each cell in PGC time (90 kHz), skipping non-first angle cells like libdvdnav.</summary>
    public long CellStart(int cellIndex)
    {
        long t = 0;
        for (var i = 0; i < cellIndex && i < Cells.Count; i++)
        {
            var c = Cells[i];
            if (c.IsAngleBlock && c.BlockMode != 1) continue;
            t += c.PlaybackTime.Ticks90k;
        }
        return t;
    }
}

public sealed record PgcEntry(int Number, int EntryId, Pgc Pgc)
{
    public bool IsEntry => (EntryId & 0x80) != 0;

    /// <summary>For menu PGCs.</summary>
    public MenuType MenuType => IsEntry ? (MenuType)(EntryId & 0x0F) : MenuType.None;

    /// <summary>For VTS title PGCs: the VTS title number this PGC starts (0 if not an entry).</summary>
    public int VtsTitle => IsEntry ? EntryId & 0x7F : 0;
}

public sealed record MenuLanguageUnit(string Language, int Exists, IReadOnlyList<PgcEntry> Pgcs);

public abstract class IfoFile
{
    public VideoAttributes MenuVideo { get; init; } = null!;
    public IReadOnlyList<AudioAttributes> MenuAudio { get; init; } = Array.Empty<AudioAttributes>();
    public IReadOnlyList<SubpAttributes> MenuSubpictures { get; init; } = Array.Empty<SubpAttributes>();
    public IReadOnlyList<MenuLanguageUnit> MenuUnits { get; init; } = Array.Empty<MenuLanguageUnit>();
    public IReadOnlyList<CellAddress> MenuCells { get; init; } = Array.Empty<CellAddress>();
    public uint MenuVobsSector { get; init; }

    public static IfoFile Parse(byte[] data) => IfoParser.Parse(data);
}

public sealed class VmgIfo : IfoFile
{
    public int TitleSetCount { get; init; }
    public Pgc? FirstPlay { get; init; }
    public IReadOnlyList<TitleInfo> Titles { get; init; } = Array.Empty<TitleInfo>();
}

public sealed class VtsIfo : IfoFile
{
    public VideoAttributes Video { get; init; } = null!;
    public IReadOnlyList<AudioAttributes> Audio { get; init; } = Array.Empty<AudioAttributes>();
    public IReadOnlyList<SubpAttributes> Subpictures { get; init; } = Array.Empty<SubpAttributes>();
    /// <summary>Per VTS title (index = vts_ttn - 1): its parts (chapters).</summary>
    public IReadOnlyList<IReadOnlyList<PartInfo>> Parts { get; init; } = Array.Empty<IReadOnlyList<PartInfo>>();
    public IReadOnlyList<PgcEntry> TitlePgcs { get; init; } = Array.Empty<PgcEntry>();
    public IReadOnlyList<CellAddress> TitleCells { get; init; } = Array.Empty<CellAddress>();
    public uint TitleVobsSector { get; init; }
}
