// SPDX-License-Identifier: GPL-2.0-or-later
// Title VOB skeleton: only the NAV packs of a VOB file, at their sector numbers. dvdnav-host serves the
// skeleton as a virtual VOB (NAV pack where recorded, an MPEG-PS padding pack elsewhere).
//
// Layout (little endian): "DVDSKEL1" | u32 version = 1 | u32 sectors | u32 navCount | 12 zero bytes
//                         then navCount x (u32 lba | 2048-byte pack), lba strictly increasing and < sectors.
using System.Buffers.Binary;
using DvdMenus.Format.Nav;

namespace DvdMenus.Format.Sidecar;

public static class Skeleton
{
    public const int HeaderSize = 32;
    public const int MaxSectors = 524288; // one VOB file is at most 1 GiB

    public static bool IsNavPack(ReadOnlySpan<byte> sector) => NavPack.IsNav(sector);

    /// <summary>Writes the skeleton of one VOB file. Returns the number of NAV packs.</summary>
    public static int Write(Stream vob, long length, Stream output)
    {
        if (length % 2048 != 0) throw new SidecarFormatException("VOB size is not a whole number of sectors");
        var sectors = length / 2048;
        if (sectors > MaxSectors) throw new SidecarFormatException("VOB larger than 1 GiB");
        var body = new MemoryStream();
        var sector = new byte[2048];
        var lba = new byte[4];
        var count = 0;
        for (uint i = 0; i < sectors; i++)
        {
            vob.ReadExactly(sector);
            if (!IsNavPack(sector)) continue;
            BinaryPrimitives.WriteUInt32LittleEndian(lba, i);
            body.Write(lba);
            body.Write(sector);
            count++;
        }
        var header = new byte[HeaderSize];
        "DVDSKEL1"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12), (uint)sectors);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), (uint)count);
        output.Write(header);
        body.Position = 0;
        body.CopyTo(output);
        return count;
    }

    public static byte[] Build(Stream vob, long length)
    {
        var ms = new MemoryStream();
        Write(vob, length, ms);
        return ms.ToArray();
    }
}
