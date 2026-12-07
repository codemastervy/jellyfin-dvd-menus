// SPDX-License-Identifier: GPL-2.0-or-later
// A seekable read-only window on one stored zip entry; owns the sidecar file handle.
using DvdMenus.Format.Sidecar;

namespace Jellyfin.Plugin.DvdMenus.Api;

public sealed class AssetStream : Stream
{
    private readonly SidecarArchive _a;
    private readonly SidecarEntry _e;
    private long _pos;

    private AssetStream(SidecarArchive a, SidecarEntry e)
    {
        _a = a;
        _e = e;
    }

    /// <summary>A window on an entry of a shared, cached archive (the archive is not disposed with the stream).</summary>
    public static AssetStream? Open(SidecarArchive a, string entry, out string sha)
    {
        sha = string.Empty;
        var e = a.Get(entry);
        if (e is null) return null;
        sha = e.Sha256;
        return new AssetStream(a, e);
    }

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
