// SPDX-License-Identifier: GPL-2.0-or-later
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DvdMenus.Format.Sidecar;

/// <summary>CRC-32 (IEEE), as used by zip and PNG.</summary>
public sealed class Crc32
{
    private static readonly uint[] Table = Build();
    private uint _c = 0xFFFFFFFF;

    private static uint[] Build()
    {
        var t = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[n] = c;
        }
        return t;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        var c = _c;
        foreach (var b in data) c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
        _c = c;
    }

    public uint Value => _c ^ 0xFFFFFFFF;

    public static uint Of(ReadOnlySpan<byte> data)
    {
        var c = new Crc32();
        c.Append(data);
        return c.Value;
    }
}

/// <summary>Writes a .dvdmenu sidecar (STORE-only zip, fixed timestamps, sha256 of each entry in an extra field).</summary>
public sealed class SidecarWriter : IDisposable
{
    private sealed record Written(string Name, uint Crc, long Size, long Offset, byte[] Sha);

    private readonly FileStream _f;
    private readonly List<Written> _entries = new();
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private bool _done;

    // 2000-01-01 00:00 in DOS format, so identical inputs give identical files
    private const ushort DosTime = 0;
    private const ushort DosDate = (20 << 9) | (1 << 5) | 1;

    private SidecarWriter(FileStream f) => _f = f;

    public static SidecarWriter Create(string path) =>
        new(new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16));

    public IReadOnlyCollection<string> Names => _names;

    public void Add(string name, ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream(data.ToArray(), false);
        Add(name, ms);
    }

    public void Add(string name, byte[] data) => Add(name, (ReadOnlySpan<byte>)data);

    public void Add(string name, Stream data)
    {
        if (_done) throw new InvalidOperationException("writer finished");
        if (!SidecarArchive.NameOk(name)) throw new SidecarFormatException($"bad entry name '{name}'");
        if (!_names.Add(name)) throw new SidecarFormatException($"duplicate entry name '{name}'");
        var nameBytes = Encoding.ASCII.GetBytes(name);
        var lho = _f.Position;
        var header = new byte[30 + nameBytes.Length];
        _f.Write(header); // placeholder, patched below
        var crc = new Crc32();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[1 << 16];
        long size = 0;
        int n;
        while ((n = data.Read(buf)) > 0)
        {
            crc.Append(buf.AsSpan(0, n));
            sha.AppendData(buf, 0, n);
            _f.Write(buf, 0, n);
            size += n;
        }
        if (_f.Position >= uint.MaxValue) throw new SidecarFormatException("sidecar would exceed 4 GiB (zip64 is not used)");
        var end = _f.Position;
        WriteLocal(header, nameBytes, crc.Value, (uint)size);
        _f.Position = lho;
        _f.Write(header);
        _f.Position = end;
        _entries.Add(new Written(name, crc.Value, size, lho, sha.GetHashAndReset()));
    }

    private static void WriteLocal(byte[] h, byte[] name, uint crc, uint size)
    {
        var s = h.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(s, 0x04034B50);
        BinaryPrimitives.WriteUInt16LittleEndian(s[4..], 10);
        BinaryPrimitives.WriteUInt16LittleEndian(s[6..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(s[8..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(s[10..], DosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(s[12..], DosDate);
        BinaryPrimitives.WriteUInt32LittleEndian(s[14..], crc);
        BinaryPrimitives.WriteUInt32LittleEndian(s[18..], size);
        BinaryPrimitives.WriteUInt32LittleEndian(s[22..], size);
        BinaryPrimitives.WriteUInt16LittleEndian(s[26..], (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(s[28..], 0);
        name.CopyTo(s[30..]);
    }

    /// <summary>Writes the central directory. Called by Dispose.</summary>
    public void Finish()
    {
        if (_done) return;
        _done = true;
        var cdStart = _f.Position;
        foreach (var e in _entries)
        {
            var name = Encoding.ASCII.GetBytes(e.Name);
            var c = new byte[46 + name.Length + 36];
            var s = c.AsSpan();
            BinaryPrimitives.WriteUInt32LittleEndian(s, 0x02014B50);
            BinaryPrimitives.WriteUInt16LittleEndian(s[4..], 0x031E); // unix, 3.0
            BinaryPrimitives.WriteUInt16LittleEndian(s[6..], 10);
            BinaryPrimitives.WriteUInt16LittleEndian(s[12..], DosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(s[14..], DosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(s[16..], e.Crc);
            BinaryPrimitives.WriteUInt32LittleEndian(s[20..], (uint)e.Size);
            BinaryPrimitives.WriteUInt32LittleEndian(s[24..], (uint)e.Size);
            BinaryPrimitives.WriteUInt16LittleEndian(s[28..], (ushort)name.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(s[30..], 36);
            BinaryPrimitives.WriteUInt32LittleEndian(s[38..], 0x81A40000); // -rw-r--r--
            BinaryPrimitives.WriteUInt32LittleEndian(s[42..], (uint)e.Offset);
            name.CopyTo(s[46..]);
            var x = s[(46 + name.Length)..];
            BinaryPrimitives.WriteUInt16LittleEndian(x, SidecarArchive.ShaExtraId);
            BinaryPrimitives.WriteUInt16LittleEndian(x[2..], 32);
            e.Sha.CopyTo(x[4..]);
            _f.Write(c);
        }
        var cdSize = _f.Position - cdStart;
        if (_f.Position + 22 >= uint.MaxValue || _entries.Count >= 0xFFFF) throw new SidecarFormatException("sidecar too large for a plain zip");
        var eocd = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(eocd, 0x06054B50);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(8), (ushort)_entries.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(eocd.AsSpan(10), (ushort)_entries.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(12), (uint)cdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(eocd.AsSpan(16), (uint)cdStart);
        _f.Write(eocd);
        _f.Flush(true);
    }

    public void Dispose()
    {
        try { Finish(); }
        finally { _f.Dispose(); }
    }
}
