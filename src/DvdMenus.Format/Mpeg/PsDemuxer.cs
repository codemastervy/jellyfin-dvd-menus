// SPDX-License-Identifier: GPL-2.0-or-later
// Minimal MPEG-2 program stream reader for one 2048-byte DVD pack. Never throws on bad input: it stops.
using System.Buffers.Binary;

namespace DvdMenus.Format.Mpeg;

/// <summary>One PES packet. For private stream 1 (0xBD) Substream is the first payload byte and is not in Payload.</summary>
public sealed record Pes(int StreamId, int? Substream, long? Pts, byte[] Payload);

public static class PsDemuxer
{
    public static List<Pes> ReadPack(ReadOnlySpan<byte> s)
    {
        var list = new List<Pes>();
        if (s.Length < 14 || s[0] != 0 || s[1] != 0 || s[2] != 1 || s[3] != 0xBA) return list;
        int pos;
        if ((s[4] & 0xC0) == 0x40) pos = 14 + (s[13] & 7); // MPEG-2 pack header
        else if ((s[4] & 0xF0) == 0x20) pos = 12;          // MPEG-1
        else return list;
        while (pos + 6 <= s.Length)
        {
            if (s[pos] != 0 || s[pos + 1] != 0 || s[pos + 2] != 1) break;
            int id = s[pos + 3];
            if (id == 0xB9) break;
            int len = BinaryPrimitives.ReadUInt16BigEndian(s[(pos + 4)..]);
            var start = pos + 6;
            var end = start + len;
            if (end > s.Length || id < 0xBB) break;
            var body = s[start..end];
            pos = end;
            if (id == 0xBB) continue;
            if (id is 0xBE or 0xBF)
            {
                list.Add(new Pes(id, null, null, body.ToArray()));
                continue;
            }
            if (body.Length < 3 || (body[0] & 0xC0) != 0x80) continue; // only MPEG-2 PES headers on DVD
            int hdr = body[2];
            if (3 + hdr > body.Length) continue;
            long? pts = null;
            if ((body[1] & 0x80) != 0 && hdr >= 5)
            {
                var p = body.Slice(3, 5);
                pts = ((long)((p[0] >> 1) & 7) << 30) | ((long)p[1] << 22) | ((long)(p[2] >> 1) << 15) | ((long)p[3] << 7) | (long)(p[4] >> 1);
            }
            var payload = body[(3 + hdr)..];
            if (id == 0xBD)
            {
                if (payload.Length < 1) continue;
                list.Add(new Pes(id, payload[0], pts, payload[1..].ToArray()));
            }
            else list.Add(new Pes(id, null, pts, payload.ToArray()));
        }
        return list;
    }
}
