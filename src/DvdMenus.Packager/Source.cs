// SPDX-License-Identifier: GPL-2.0-or-later
// Read-only access to a DVD's VIDEO_TS files, from a folder or an ISO image (ISO 9660 bridge).
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DvdMenus.Packager;

public sealed class SourceException : Exception
{
    public SourceException(string message) : base(message) { }
}

public abstract partial class DvdSource : IDisposable
{
    [GeneratedRegex("^(VIDEO_TS\\.(IFO|BUP|VOB)|VTS_[0-9]{2}_[0-9]\\.(IFO|BUP|VOB))$")]
    private static partial Regex FileName();

    public static bool IsDvdFile(string name) => FileName().IsMatch(name);

    /// <summary>What to pass to ffmpeg's dvdvideo demuxer and dvdnav-host --dir.</summary>
    public abstract string DiscPath { get; }

    /// <summary>Uppercase names of the files in VIDEO_TS.</summary>
    public abstract IReadOnlyList<string> Files { get; }

    public abstract long Length(string name);

    public abstract Stream Open(string name);

    public bool Has(string name) => Files.Contains(name);

    public byte[] ReadAll(string name, int max = 64 * 1024 * 1024)
    {
        var len = Length(name);
        if (len > max) throw new SourceException($"{name} is larger than expected");
        using var s = Open(name);
        var b = new byte[len];
        s.ReadExactly(b);
        return b;
    }

    /// <summary>sha256 over the IFO files in name order (name, length and bytes): the disc id.</summary>
    public string DiscId()
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var f in Files.Where(f => f.EndsWith(".IFO", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            var b = ReadAll(f);
            h.AppendData(Encoding.ASCII.GetBytes(f + ":" + b.Length + ":"));
            h.AppendData(b);
        }
        return Convert.ToHexStringLower(h.GetHashAndReset());
    }

    public static DvdSource FromPath(string path)
    {
        if (Directory.Exists(path)) return new FolderSource(path);
        if (File.Exists(path)) return new IsoSource(path);
        throw new SourceException($"not found: {path}");
    }

    public virtual void Dispose() { }
}

public sealed class FolderSource : DvdSource
{
    private readonly string _videoTs;
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);

    public FolderSource(string path)
    {
        var full = Path.GetFullPath(path);
        var vts = Directory.EnumerateDirectories(full).FirstOrDefault(d => Path.GetFileName(d).Equals("VIDEO_TS", StringComparison.OrdinalIgnoreCase));
        if (Path.GetFileName(full).Equals("VIDEO_TS", StringComparison.OrdinalIgnoreCase)) vts = full;
        _videoTs = vts ?? throw new SourceException($"no VIDEO_TS folder in {path}");
        foreach (var f in Directory.EnumerateFiles(_videoTs))
        {
            var info = new FileInfo(f);
            if (info.LinkTarget is not null) continue; // never follow links out of the folder
            var n = Path.GetFileName(f).ToUpperInvariant();
            if (IsDvdFile(n)) _files[n] = f;
        }
        if (!_files.ContainsKey("VIDEO_TS.IFO")) throw new SourceException("VIDEO_TS.IFO missing");
        DiscPath = Path.GetDirectoryName(_videoTs)!;
    }

    public override string DiscPath { get; }
    public override IReadOnlyList<string> Files => _files.Keys.Order(StringComparer.Ordinal).ToList();
    private string PathOf(string name) => _files.TryGetValue(name, out var p) ? p : throw new SourceException($"{name} is missing from the backup");
    public override long Length(string name) => new FileInfo(PathOf(name)).Length;
    public override Stream Open(string name) => new FileStream(PathOf(name), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
}

/// <summary>Minimal ISO 9660 reader: finds VIDEO_TS in the root directory. DVD-Video images always carry this bridge.</summary>
public sealed class IsoSource : DvdSource
{
    private const int Sector = 2048;
    private readonly FileStream _f;
    private readonly Dictionary<string, (long Offset, long Length)> _files = new(StringComparer.Ordinal);

    public IsoSource(string path)
    {
        DiscPath = Path.GetFullPath(path);
        _f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        try
        {
            var pvd = Read(16L * Sector, Sector);
            if (pvd[0] != 1 || Encoding.ASCII.GetString(pvd, 1, 5) != "CD001") throw new SourceException("not an ISO 9660 image");
            var root = pvd.AsSpan(156, 34);
            var (rootLba, rootLen) = (BinaryPrimitives.ReadUInt32LittleEndian(root[2..]), BinaryPrimitives.ReadUInt32LittleEndian(root[10..]));
            var vts = Dir(rootLba, rootLen).FirstOrDefault(e => e.IsDir && e.Name == "VIDEO_TS");
            if (vts.Name is null) throw new SourceException("no VIDEO_TS in the image");
            foreach (var e in Dir(vts.Lba, vts.Length))
            {
                if (e.IsDir) continue;
                var n = e.Name.Split(';')[0].ToUpperInvariant();
                var off = (long)e.Lba * Sector;
                if (IsDvdFile(n) && off + e.Length <= _f.Length) _files[n] = (off, e.Length);
            }
            if (!_files.ContainsKey("VIDEO_TS.IFO")) throw new SourceException("VIDEO_TS.IFO missing in the image");
        }
        catch
        {
            _f.Dispose();
            throw;
        }
    }

    private byte[] Read(long at, int n)
    {
        if (at < 0 || at + n > _f.Length) throw new SourceException("ISO structure outside the image");
        var b = new byte[n];
        for (var got = 0; got < n;)
        {
            var r = RandomAccess.Read(_f.SafeFileHandle, b.AsSpan(got), at + got);
            if (r <= 0) throw new SourceException("the image ends early");
            got += r;
        }
        return b;
    }

    private IEnumerable<(string Name, bool IsDir, uint Lba, uint Length)> Dir(uint lba, uint len)
    {
        if (len > 1 << 20) throw new SourceException("directory too large");
        var d = Read((long)lba * Sector, (int)len);
        var p = 0;
        while (p < d.Length)
        {
            int rl = d[p];
            if (rl == 0) { p = (p / Sector + 1) * Sector; continue; }
            if (p + rl > d.Length || rl < 34) yield break;
            var r = d.AsSpan(p, rl);
            int nl = r[32];
            if (33 + nl <= rl && !(nl == 1 && r[33] <= 1))
                yield return (Encoding.ASCII.GetString(r.Slice(33, nl)), (r[25] & 2) != 0,
                    BinaryPrimitives.ReadUInt32LittleEndian(r[2..]), BinaryPrimitives.ReadUInt32LittleEndian(r[10..]));
            p += rl;
        }
    }

    public override string DiscPath { get; }
    public override IReadOnlyList<string> Files => _files.Keys.Order(StringComparer.Ordinal).ToList();
    private (long Offset, long Length) At(string name) => _files.TryGetValue(name, out var f) ? f : throw new SourceException($"{name} is missing from the image");
    public override long Length(string name) => At(name).Length;

    public override Stream Open(string name)
    {
        var (off, len) = At(name);
        var f = new FileStream(DiscPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        return new Window(f, off, len);
    }

    public override void Dispose() => _f.Dispose();

    private sealed class Window : Stream
    {
        private readonly FileStream _f;
        private readonly long _off, _len;
        private long _pos;
        public Window(FileStream f, long off, long len) { _f = f; _off = off; _len = len; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _len;
        public override long Position { get => _pos; set => _pos = Math.Clamp(value, 0, _len); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, _len - _pos);
            if (n <= 0) return 0;
            _f.Position = _off + _pos;
            n = _f.Read(buffer, offset, n);
            _pos += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) =>
            Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _pos + offset, _ => _len + offset };
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) _f.Dispose(); base.Dispose(disposing); }
    }
}
