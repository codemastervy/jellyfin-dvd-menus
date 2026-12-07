// SPDX-License-Identifier: GPL-2.0-or-later
// Renders DVD subpictures and button highlights to RGBA, and encodes PNG (no external libraries).
using System.Buffers.Binary;
using System.IO.Compression;
using DvdMenus.Format.Sidecar;
using DvdMenus.Format.Spu;

namespace DvdMenus.Format.Overlay;

public readonly record struct Rgba(byte R, byte G, byte B, byte A);

public sealed class RgbaImage
{
    public RgbaImage(int width, int height)
    {
        Width = width;
        Height = height;
        Data = new byte[width * height * 4];
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] Data { get; }

    public Rgba Pixel(int x, int y)
    {
        var i = (y * Width + x) * 4;
        return new Rgba(Data[i], Data[i + 1], Data[i + 2], Data[i + 3]);
    }

    public void Set(int x, int y, Rgba p)
    {
        var i = (y * Width + x) * 4;
        Data[i] = p.R;
        Data[i + 1] = p.G;
        Data[i + 2] = p.B;
        Data[i + 3] = p.A;
    }

    public bool IsEmpty() { for (var i = 3; i < Data.Length; i += 4) if (Data[i] != 0) return false; return true; }
}

public static class Colors
{
    /// <summary>DVD palette entry 0x00YYCrCb to RGB, BT.601 limited range (what DVD players use).</summary>
    public static (int R, int G, int B) YCrCbToRgb(uint e)
    {
        double y = (e >> 16) & 0xFF, cr = (e >> 8) & 0xFF, cb = e & 0xFF;
        var yy = 1.164 * (y - 16);
        static int C(double v) => (int)Math.Clamp(Math.Round(v), 0, 255);
        return (C(yy + 1.596 * (cr - 128)), C(yy - 0.813 * (cr - 128) - 0.391 * (cb - 128)), C(yy + 2.018 * (cb - 128)));
    }

    public static Rgba Entry(uint[] palette, int index, int contrast)
    {
        if (contrast == 0) return default;
        var (r, g, b) = YCrCbToRgb(palette[index & 15]);
        return new Rgba((byte)r, (byte)g, (byte)b, (byte)(contrast * 255 / 15));
    }
}

public static class OverlayRenderer
{
    /// <summary>The subpicture as the disc displays it (its own colour/contrast), on a full frame.</summary>
    public static RgbaImage RenderBase(SpuImage img, uint[] palette, int frameWidth, int frameHeight)
    {
        var f = new RgbaImage(frameWidth, frameHeight);
        var lut = new Rgba[4];
        for (var i = 0; i < 4; i++) lut[i] = Colors.Entry(palette, img.ColorIndex[i], img.Contrast[i]);
        for (var y = 0; y < img.Height; y++)
        {
            var fy = img.Y + y;
            if (fy < 0 || fy >= frameHeight) continue;
            for (var x = 0; x < img.Width; x++)
            {
                var fx = img.X + x;
                if (fx < 0 || fx >= frameWidth) continue;
                var p = lut[img.At(x, y)];
                if (p.A != 0) f.Set(fx, fy, p);
            }
        }
        return f;
    }

    /// <summary>
    /// One button area recoloured with an HLI colour entry (btn_coli): high 16 bits are palette nibbles for pixel
    /// values 3,2,1,0 (most significant first), low 16 bits the matching contrast nibbles — as libdvdnav applies them.
    /// Coordinates are frame coordinates, inclusive.
    /// </summary>
    public static RgbaImage RenderButton(SpuImage img, uint[] palette, int x0, int y0, int x1, int y1, uint coli)
    {
        var w = Math.Max(0, x1 - x0 + 1);
        var h = Math.Max(0, y1 - y0 + 1);
        var f = new RgbaImage(Math.Max(w, 1), Math.Max(h, 1));
        var lut = new Rgba[4];
        for (var i = 0; i < 4; i++)
            lut[i] = Colors.Entry(palette, (int)(coli >> (16 + 4 * i)) & 15, (int)(coli >> (4 * i)) & 15);
        for (var y = 0; y < h; y++)
        {
            var sy = y0 + y - img.Y;
            if (sy < 0 || sy >= img.Height) continue;
            for (var x = 0; x < w; x++)
            {
                var sx = x0 + x - img.X;
                if (sx < 0 || sx >= img.Width) continue;
                f.Set(x, y, lut[img.At(sx, sy)]);
            }
        }
        return f;
    }
}

public static class Png
{
    public static byte[] Encode(RgbaImage img)
    {
        var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Optimal, true))
        {
            var row = img.Width * 4;
            for (var y = 0; y < img.Height; y++)
            {
                z.WriteByte(0);
                z.Write(img.Data, y * row, row);
            }
        }
        var o = new MemoryStream();
        o.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)img.Width);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)img.Height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        Chunk(o, "IHDR", ihdr);
        Chunk(o, "IDAT", raw.ToArray());
        Chunk(o, "IEND", Array.Empty<byte>());
        return o.ToArray();
    }

    private static void Chunk(Stream o, string type, byte[] data)
    {
        var len = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        o.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type);
        o.Write(t);
        o.Write(data);
        var crc = new Crc32();
        crc.Append(t);
        crc.Append(data);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc.Value);
        o.Write(len);
    }
}
