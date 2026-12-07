// SPDX-License-Identifier: GPL-2.0-or-later
// DVD subpicture (SPU) decoder: control sequences + 2-bit run-length bitmap.
using System.Buffers.Binary;

namespace DvdMenus.Format.Spu;

public sealed class SpuFormatException : Exception
{
    public SpuFormatException(string message) : base(message) { }
}

public sealed class SpuImage
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>Pixel values 0..3, row-major.</summary>
    public byte[] Pixels { get; init; } = Array.Empty<byte>();
    /// <summary>Palette index (0..15) for pixel values 0..3.</summary>
    public byte[] ColorIndex { get; init; } = new byte[4];
    /// <summary>Contrast (0..15) for pixel values 0..3.</summary>
    public byte[] Contrast { get; init; } = new byte[4];
    public bool Forced { get; init; }
    /// <summary>Start delay of the display command, in 1024/90000 s units.</summary>
    public int StartDelay { get; init; }
    /// <summary>Delay of the stop command (1024/90000 s units), or -1 when the packet never stops itself.</summary>
    public int StopDelay { get; init; } = -1;

    public byte At(int x, int y) => Pixels[y * Width + x];
}

public static class SpuDecoder
{
    public const int MaxSize = 1024;

    public static SpuImage Decode(ReadOnlySpan<byte> d)
    {
        if (d.Length < 4) throw new SpuFormatException("SPU packet too short");
        int size = BinaryPrimitives.ReadUInt16BigEndian(d);
        int ctrl = BinaryPrimitives.ReadUInt16BigEndian(d[2..]);
        if (size < 4 || size > d.Length) throw new SpuFormatException("bad SPU size");
        d = d[..size];
        if (ctrl < 4 || ctrl + 4 > size) throw new SpuFormatException("bad SPU control offset");

        byte[]? colors = null, contrast = null;
        int x1 = -1, x2 = -1, y1 = -1, y2 = -1, top = -1, bottom = -1, startDelay = 0, stopDelay = -1;
        var forced = false;
        var seq = ctrl;
        var seen = new HashSet<int>();
        while (seen.Add(seq))
        {
            if (seq + 4 > size || seen.Count > 64) throw new SpuFormatException("bad SPU control sequence");
            int delay = BinaryPrimitives.ReadUInt16BigEndian(d[seq..]);
            int next = BinaryPrimitives.ReadUInt16BigEndian(d[(seq + 2)..]);
            var p = seq + 4;
            var done = false;
            while (!done)
            {
                if (p >= size) throw new SpuFormatException("SPU command past the end");
                int cmd = d[p++];
                switch (cmd)
                {
                    case 0x00: forced = true; startDelay = delay; break;
                    case 0x01: startDelay = delay; break;
                    case 0x02: stopDelay = delay; break;
                    case 0x03:
                        Need(p, 2, size);
                        colors = new[] { (byte)(d[p + 1] & 15), (byte)(d[p + 1] >> 4), (byte)(d[p] & 15), (byte)(d[p] >> 4) };
                        p += 2;
                        break;
                    case 0x04:
                        Need(p, 2, size);
                        contrast = new[] { (byte)(d[p + 1] & 15), (byte)(d[p + 1] >> 4), (byte)(d[p] & 15), (byte)(d[p] >> 4) };
                        p += 2;
                        break;
                    case 0x05:
                        Need(p, 6, size);
                        x1 = (d[p] << 4) | (d[p + 1] >> 4);
                        x2 = ((d[p + 1] & 15) << 8) | d[p + 2];
                        y1 = (d[p + 3] << 4) | (d[p + 4] >> 4);
                        y2 = ((d[p + 4] & 15) << 8) | d[p + 5];
                        p += 6;
                        break;
                    case 0x06:
                        Need(p, 4, size);
                        top = BinaryPrimitives.ReadUInt16BigEndian(d[p..]);
                        bottom = BinaryPrimitives.ReadUInt16BigEndian(d[(p + 2)..]);
                        p += 4;
                        break;
                    case 0x07:
                        // change colour/contrast (rare): skip its declared size
                        Need(p, 2, size);
                        p += BinaryPrimitives.ReadUInt16BigEndian(d[p..]);
                        break;
                    case 0xFF: done = true; break;
                    default: throw new SpuFormatException($"unknown SPU command 0x{cmd:X2}");
                }
            }
            if (next == seq) break;
            seq = next;
        }
        if (x1 < 0 || top < 0) throw new SpuFormatException("SPU without display area or bitmap offsets");
        var w = x2 - x1 + 1;
        var h = y2 - y1 + 1;
        if (w <= 0 || h <= 0 || w > MaxSize || h > MaxSize) throw new SpuFormatException("bad SPU display area");
        if (top >= ctrl || bottom >= ctrl) throw new SpuFormatException("SPU bitmap offsets outside the data");
        var px = new byte[w * h];
        DecodeField(d[..ctrl], top, px, w, h, 0);
        DecodeField(d[..ctrl], bottom, px, w, h, 1);
        return new SpuImage
        {
            X = x1, Y = y1, Width = w, Height = h, Pixels = px,
            ColorIndex = colors ?? new byte[] { 0, 1, 2, 3 },
            Contrast = contrast ?? new byte[] { 0, 15, 15, 15 },
            Forced = forced, StartDelay = startDelay, StopDelay = stopDelay,
        };
    }

    private static void Need(int p, int n, int size)
    {
        if (p + n > size) throw new SpuFormatException("SPU command arguments past the end");
    }

    /// <summary>Decodes one interlaced field. Running out of data leaves the rest transparent (as players do).</summary>
    private static void DecodeField(ReadOnlySpan<byte> d, int offset, byte[] px, int w, int h, int firstRow)
    {
        var nib = offset * 2;
        var limit = d.Length * 2;
        int Next(ReadOnlySpan<byte> data, ref int n)
        {
            if (n >= limit) return -1;
            var b = data[n >> 1];
            var v = (n & 1) == 0 ? b >> 4 : b & 15;
            n++;
            return v;
        }
        for (var y = firstRow; y < h; y += 2)
        {
            var x = 0;
            while (x < w)
            {
                var v = Next(d, ref nib);
                if (v < 0) return;
                if (v < 0x4)
                {
                    var n1 = Next(d, ref nib);
                    if (n1 < 0) return;
                    v = (v << 4) | n1;
                    if (v < 0x10)
                    {
                        var n2 = Next(d, ref nib);
                        if (n2 < 0) return;
                        v = (v << 4) | n2;
                        if (v < 0x40)
                        {
                            var n3 = Next(d, ref nib);
                            if (n3 < 0) return;
                            v = (v << 4) | n3;
                        }
                    }
                }
                var len = v >> 2;
                var c = (byte)(v & 3);
                if (len == 0 || x + len > w) len = w - x;
                px.AsSpan(y * w + x, len).Fill(c);
                x += len;
            }
            if ((nib & 1) == 1) nib++;
        }
    }
}

/// <summary>A complete SPU packet for one subpicture substream.</summary>
public readonly record struct SpuPacket(int Substream, long? Pts, byte[] Data);

/// <summary>Joins SPU fragments that span several PES packets, per substream.</summary>
public sealed class SpuAssembler
{
    private sealed class Pending
    {
        public required byte[] Buffer;
        public int Filled;
        public long? Pts;
    }

    private readonly Dictionary<int, Pending> _pending = new();

    public SpuPacket? Push(int substream, long? pts, ReadOnlySpan<byte> payload)
    {
        if (!_pending.TryGetValue(substream, out var p))
        {
            if (payload.Length < 2) return null;
            int size = BinaryPrimitives.ReadUInt16BigEndian(payload);
            if (size < 4) return null;
            p = new Pending { Buffer = new byte[size], Pts = pts };
            _pending[substream] = p;
        }
        var take = Math.Min(payload.Length, p.Buffer.Length - p.Filled);
        payload[..take].CopyTo(p.Buffer.AsSpan(p.Filled));
        p.Filled += take;
        if (p.Filled < p.Buffer.Length) return null;
        _pending.Remove(substream);
        return new SpuPacket(substream, p.Pts, p.Buffer);
    }

    public void Reset() => _pending.Clear();
}
