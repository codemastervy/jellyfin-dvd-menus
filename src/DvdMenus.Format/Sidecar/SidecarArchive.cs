// SPDX-License-Identifier: GPL-2.0-or-later
// Reader for .dvdmenu sidecars: a restricted zip (STORE only, no comment, no zip64). The rules match
// native/dvdnav-host/zipvfs.c so the plugin and the helper accept exactly the same files.
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DvdMenus.Format.Sidecar;

public sealed class SidecarFormatException : Exception
{
    public SidecarFormatException(string message, bool transient = false) : base(message) => Transient = transient;

    /// <summary>The file could not be read (permissions, a network share that went away): it may be fine the next time.</summary>
    public bool Transient { get; }
}

public sealed class SidecarLimits
{
    public int MaxEntries { get; init; } = 20000;
    public long MaxTotalBytes { get; init; } = uint.MaxValue; // no zip64: everything below 4 GiB
    public int MaxManifestBytes { get; init; } = 2 * 1024 * 1024;
    public int MaxNameLength { get; init; } = 128;
    public int MaxReadAllBytes { get; init; } = 64 * 1024 * 1024;

    public static SidecarLimits Default { get; } = new();
}

public sealed class SidecarEntry
{
    internal SidecarArchive? Owner;
    private string? _sha;

    public required string Name { get; init; }
    public long Length { get; init; }
    /// <summary>Absolute offset of the stored bytes in the archive file (for HTTP range serving).</summary>
    public long DataOffset { get; init; }
    public uint Crc32 { get; init; }

    /// <summary>Lowercase hex sha256 of the entry: from the writer's extra field, else computed on first use.</summary>
    public string Sha256
    {
        get
        {
            if (_sha is null && Owner is not null) _sha = Owner.ComputeSha256(this);
            return _sha ?? "";
        }
        init => _sha = value;
    }
}

public sealed class SidecarArchive : IDisposable
{
    internal const ushort ShaExtraId = 0x4D44; // "DM"
    private readonly SafeFileHandle _h;
    private readonly Dictionary<string, SidecarEntry> _byName;
    private readonly SidecarLimits _limits;

    public string Path { get; }
    public long FileLength { get; }
    public IReadOnlyList<SidecarEntry> Entries { get; }

    private SidecarArchive(string path, SafeFileHandle h, long len, List<SidecarEntry> entries, SidecarLimits limits)
    {
        Path = path;
        _h = h;
        FileLength = len;
        Entries = entries;
        _byName = entries.ToDictionary(e => e.Name, StringComparer.Ordinal);
        _limits = limits;
        foreach (var e in entries) e.Owner = this;
    }

    public static SidecarArchive Open(string path, SidecarLimits? limits = null)
    {
        limits ??= SidecarLimits.Default;
        SafeFileHandle h;
        try { h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SidecarFormatException("cannot open: " + e.Message, transient: true); }
        try
        {
            var len = RandomAccess.GetLength(h);
            var entries = ReadDirectory(h, len, limits);
            return new SidecarArchive(path, h, len, entries, limits);
        }
        catch (Exception e)
        {
            h.Dispose();
            if (e is SidecarFormatException) throw;
            if (e is IOException) throw new SidecarFormatException("cannot read: " + e.Message, transient: true);
            if (e is ArgumentException or OverflowException or IndexOutOfRangeException)
                throw new SidecarFormatException("malformed sidecar: " + e.Message);
            throw;
        }
    }

    private static byte[] ReadAt(SafeFileHandle h, long at, int n, long fileLen)
    {
        if (at < 0 || n < 0 || at + n > fileLen) throw new SidecarFormatException("read outside the file");
        var b = new byte[n];
        var got = 0;
        while (got < n)
        {
            var r = RandomAccess.Read(h, b.AsSpan(got), at + got);
            if (r <= 0) throw new SidecarFormatException("short read");
            got += r;
        }
        return b;
    }

    public static bool NameOk(string name, int maxLength = 128)
    {
        if (name.Length == 0 || name.Length > maxLength) return false;
        if (name[0] == '/' || name[^1] == '/' || name.Contains("..", StringComparison.Ordinal) || name.Contains("//", StringComparison.Ordinal)) return false;
        foreach (var c in name)
            if (!(c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '/' or '_' or '.' or '-')) return false;
        return true;
    }

    private static List<SidecarEntry> ReadDirectory(SafeFileHandle h, long len, SidecarLimits limits)
    {
        if (len < 22) throw new SidecarFormatException("too short for a zip");
        if (len > limits.MaxTotalBytes) throw new SidecarFormatException("sidecar larger than the limit");
        var eocd = ReadAt(h, len - 22, 22, len);
        if (BinaryPrimitives.ReadUInt32LittleEndian(eocd) != 0x06054B50) throw new SidecarFormatException("no end record (zip comments are not allowed)");
        int disk = BinaryPrimitives.ReadUInt16LittleEndian(eocd.AsSpan(4));
        int cdDisk = BinaryPrimitives.ReadUInt16LittleEndian(eocd.AsSpan(6));
        int nDisk = BinaryPrimitives.ReadUInt16LittleEndian(eocd.AsSpan(8));
        int n = BinaryPrimitives.ReadUInt16LittleEndian(eocd.AsSpan(10));
        long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(eocd.AsSpan(12));
        long cdOff = BinaryPrimitives.ReadUInt32LittleEndian(eocd.AsSpan(16));
        int comment = BinaryPrimitives.ReadUInt16LittleEndian(eocd.AsSpan(20));
        if (disk != 0 || cdDisk != 0 || nDisk != n || comment != 0) throw new SidecarFormatException("multi-disk or commented zip");
        if (n == 0xFFFF || cdOff == 0xFFFFFFFF) throw new SidecarFormatException("zip64 is not allowed");
        if (n > limits.MaxEntries) throw new SidecarFormatException("too many entries");
        if (cdOff + cdSize != len - 22) throw new SidecarFormatException("central directory not directly before the end record");
        if (cdSize > 64L * 1024 * 1024) throw new SidecarFormatException("central directory too large");
        var cd = ReadAt(h, cdOff, (int)cdSize, len);
        var list = new List<SidecarEntry>(n);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        var p = 0;
        for (var i = 0; i < n; i++)
        {
            if (p + 46 > cd.Length) throw new SidecarFormatException("central directory truncated");
            var c = cd.AsSpan(p);
            if (BinaryPrimitives.ReadUInt32LittleEndian(c) != 0x02014B50) throw new SidecarFormatException("bad central header");
            int flags = BinaryPrimitives.ReadUInt16LittleEndian(c[8..]);
            int method = BinaryPrimitives.ReadUInt16LittleEndian(c[10..]);
            var crc = BinaryPrimitives.ReadUInt32LittleEndian(c[16..]);
            long csize = BinaryPrimitives.ReadUInt32LittleEndian(c[20..]);
            long usize = BinaryPrimitives.ReadUInt32LittleEndian(c[24..]);
            int nlen = BinaryPrimitives.ReadUInt16LittleEndian(c[28..]);
            int xlen = BinaryPrimitives.ReadUInt16LittleEndian(c[30..]);
            int clen = BinaryPrimitives.ReadUInt16LittleEndian(c[32..]);
            int diskStart = BinaryPrimitives.ReadUInt16LittleEndian(c[34..]);
            long lho = BinaryPrimitives.ReadUInt32LittleEndian(c[42..]);
            if (p + 46 + nlen + xlen + clen > cd.Length) throw new SidecarFormatException("central directory truncated");
            if ((flags & 0x41) != 0) throw new SidecarFormatException("encrypted entries are not allowed");
            if (method != 0) throw new SidecarFormatException("only stored (uncompressed) entries are allowed");
            if (csize != usize || csize == 0xFFFFFFFF || lho == 0xFFFFFFFF) throw new SidecarFormatException("bad entry sizes");
            if (clen != 0 || diskStart != 0) throw new SidecarFormatException("entry comments are not allowed");
            var name = Encoding.ASCII.GetString(c.Slice(46, nlen));
            if (!NameOk(name, limits.MaxNameLength)) throw new SidecarFormatException("bad entry name");
            if (!names.Add(name)) throw new SidecarFormatException("duplicate entry name");
            string? sha = null;
            var x = c.Slice(46 + nlen, xlen);
            while (x.Length >= 4)
            {
                int id = BinaryPrimitives.ReadUInt16LittleEndian(x);
                int sz = BinaryPrimitives.ReadUInt16LittleEndian(x[2..]);
                if (4 + sz > x.Length) throw new SidecarFormatException("bad extra field");
                if (id == 0x0001) throw new SidecarFormatException("zip64 is not allowed");
                if (id == ShaExtraId && sz == 32) sha = Convert.ToHexStringLower(x.Slice(4, 32));
                x = x[(4 + sz)..];
            }
            // local header
            var lh = ReadAt(h, lho, 30, len);
            if (BinaryPrimitives.ReadUInt32LittleEndian(lh) != 0x04034B50) throw new SidecarFormatException("bad local header");
            if (BinaryPrimitives.ReadUInt16LittleEndian(lh.AsSpan(8)) != 0) throw new SidecarFormatException("local method differs");
            int lnlen = BinaryPrimitives.ReadUInt16LittleEndian(lh.AsSpan(26));
            int lxlen = BinaryPrimitives.ReadUInt16LittleEndian(lh.AsSpan(28));
            if (lnlen != nlen) throw new SidecarFormatException("local name differs");
            var lname = Encoding.ASCII.GetString(ReadAt(h, lho + 30, lnlen, len));
            if (lname != name) throw new SidecarFormatException("local name differs");
            var dataOff = lho + 30 + lnlen + lxlen;
            if (dataOff + csize > cdOff) throw new SidecarFormatException("entry data outside the archive");
            if (name == "manifest.json" && csize > limits.MaxManifestBytes) throw new SidecarFormatException("manifest too large");
            total += csize;
            if (total > limits.MaxTotalBytes) throw new SidecarFormatException("entries larger than the limit");
            list.Add(new SidecarEntry { Name = name, Length = csize, DataOffset = dataOff, Crc32 = crc, Sha256 = sha! });
            p += 46 + nlen + xlen + clen;
        }
        if (p != cd.Length) throw new SidecarFormatException("trailing bytes in the central directory");
        // no overlapping data (also catches two entries sharing bytes)
        var sorted = list.OrderBy(e => e.DataOffset).ToList();
        for (var i = 1; i < sorted.Count; i++)
            if (sorted[i].DataOffset < sorted[i - 1].DataOffset + sorted[i - 1].Length) throw new SidecarFormatException("overlapping entries");
        return list;
    }

    public SidecarEntry? Get(string name) => _byName.GetValueOrDefault(name);

    public SidecarEntry Require(string name) => Get(name) ?? throw new SidecarFormatException($"missing entry {name}");

    public byte[] ReadAll(string name)
    {
        var e = Require(name);
        if (e.Length > _limits.MaxReadAllBytes) throw new SidecarFormatException($"{name} is too large to read whole");
        return ReadAt(_h, e.DataOffset, (int)e.Length, FileLength);
    }

    /// <summary>Reads part of an entry; offset/count are clamped to the entry.</summary>
    public int Read(SidecarEntry e, long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset >= e.Length) return 0;
        var n = (int)Math.Min(buffer.Length, e.Length - offset);
        var got = 0;
        while (got < n)
        {
            var r = RandomAccess.Read(_h, buffer.Slice(got, n - got), e.DataOffset + offset + got);
            if (r <= 0) break;
            got += r;
        }
        return got;
    }

    /// <summary>A read-only, seekable stream over one entry.</summary>
    public Stream OpenRead(string name) => new EntryStream(this, Require(name));

    /// <summary>Checks the stored CRC-32 (and sha256 when the writer recorded one).</summary>
    public bool Verify(string name)
    {
        var e = Require(name);
        var crc = new Crc32();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[1 << 16];
        long off = 0;
        while (off < e.Length)
        {
            var n = Read(e, off, buf);
            if (n <= 0) return false;
            crc.Append(buf.AsSpan(0, n));
            sha.AppendData(buf, 0, n);
            off += n;
        }
        if (crc.Value != e.Crc32) return false;
        return Convert.ToHexStringLower(sha.GetHashAndReset()) == e.Sha256;
    }

    internal string ComputeSha256(SidecarEntry e)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[1 << 16];
        long off = 0;
        while (off < e.Length)
        {
            var n = Read(e, off, buf);
            if (n <= 0) break;
            sha.AppendData(buf, 0, n);
            off += n;
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    public void Dispose() => _h.Dispose();

    private sealed class EntryStream : Stream
    {
        private readonly SidecarArchive _a;
        private readonly SidecarEntry _e;
        private long _pos;

        public EntryStream(SidecarArchive a, SidecarEntry e) { _a = a; _e = e; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _e.Length;
        public override long Position { get => _pos; set => _pos = Math.Clamp(value, 0, _e.Length); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            var n = _a.Read(_e, _pos, buffer);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) =>
            Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _pos + offset, _ => _e.Length + offset };
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
