// SPDX-License-Identifier: GPL-2.0-or-later
// Client for native/dvdnav-host: one process per session, line protocol on stdin/stdout.
// The process is started with an argv array (no shell). Every request has a timeout; on timeout,
// crash or protocol error the process is killed and the client becomes unusable (HostException).
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DvdMenus.Format.Host;

public sealed class HostException : Exception
{
    public HostException(string message) : base(message) { }
}

public sealed record HostButton(int X0, int Y0, int X1, int Y1, int Up, int Down, int Left, int Right, int Auto, int Coln);

public sealed record HostButtons(int N, int Cur, [property: JsonPropertyName("hli_ss")] int HliSs,
    [property: JsonPropertyName("s_ptm")] uint SPtm, [property: JsonPropertyName("e_ptm")] uint EPtm,
    [property: JsonPropertyName("se_e_ptm")] uint SeEPtm, int Groups, int Fosl, int Foac,
    uint[][] Colit, IReadOnlyList<HostButton> List);

/// <summary>State as reported by dvdnav-host (see engine.c eng_state_json).</summary>
public sealed record HostState(
    long V, string Phase, string Domain, int Vts, int Title, int Part, int Pgcn, int Pgn, int Cell, long Time, int Still, int Hop,
    int Aspect, int Audio, int Spu, int Angle, int Angles, int[] Sprm, int[] Gprm, uint[]? Vobu, HostButtons? Buttons, string? Error)
{
    public bool InTitle => Domain == "VTS";
    public bool InMenu => Domain is "VMGM" or "VTSM";

    /// <summary>A short identity of where the VM is, for exploration (no times).</summary>
    public string Place => $"{Domain}/{Vts}/{Pgcn}/{Cell}/{Phase}";

    public string Registers => string.Join(',', Gprm ?? Array.Empty<int>());
}

public sealed record HostReply(int R, HostState? State, string? Error, bool Fatal);

public sealed class HostOptions
{
    public required string HostPath { get; init; }
    /// <summary>False only for local tests on systems without seccomp (macOS).</summary>
    public bool Sandbox { get; init; } = true;
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan StartTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

public sealed class HostClient : IAsyncDisposable, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 8 };
    private readonly Process _p;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly StringBuilder _stderr = new();
    private readonly LineReader _stdout;
    private volatile bool _dead;

    private HostClient(Process p)
    {
        _p = p;
        _stdout = new LineReader(p.StandardOutput);
        _ = DrainErrorsAsync(p.StandardError);
    }

    /// <summary>Keeps the first 8 KB of the helper's log and reads the rest away, so it never blocks and never fills memory.</summary>
    private async Task DrainErrorsAsync(StreamReader err)
    {
        var buf = new char[1024];
        try
        {
            int n;
            while ((n = await err.ReadAsync(buf.AsMemory()).ConfigureAwait(false)) > 0)
                lock (_stderr) _stderr.Append(buf, 0, Math.Min(n, Math.Max(0, 8192 - _stderr.Length)));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
    }

    /// <summary>Reads lines of a limited length: the helper handles hostile discs, so its output is not trusted either.</summary>
    internal sealed class LineReader
    {
        public const int MaxLine = 1 << 20;
        private readonly TextReader _r;
        private readonly char[] _buf = new char[8192];
        private int _pos, _len;

        public LineReader(TextReader r) => _r = r;

        /// <summary>The next line, null at the end; throws HostException when it is longer than <see cref="MaxLine"/>.</summary>
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct)
        {
            StringBuilder? sb = null;
            while (true)
            {
                if (_pos == _len)
                {
                    _pos = 0;
                    _len = await _r.ReadAsync(_buf.AsMemory(), ct).ConfigureAwait(false);
                    if (_len <= 0)
                    {
                        _len = 0;
                        return sb?.ToString();
                    }
                }
                var span = _buf.AsSpan(_pos, _len - _pos);
                var nl = span.IndexOf('\n');
                var part = nl < 0 ? span : span[..nl];
                if ((sb?.Length ?? 0) + part.Length > MaxLine) throw new HostException("reply too large");
                _pos += nl < 0 ? part.Length : nl + 1;
                if (nl >= 0 && sb is null) return part.ToString();
                (sb ??= new StringBuilder()).Append(part);
                if (nl >= 0) return sb.ToString();
            }
        }
    }

    public string StdErr { get { lock (_stderr) return _stderr.ToString(); } }
    public bool IsAlive => !_dead && !_p.HasExited;

    /// <summary>Starts a host on a sidecar file (path from trusted server-side state, never from a request).</summary>
    public static HostClient StartSidecar(HostOptions o, string sidecarPath)
    {
        var args = new List<string> { "serve", sidecarPath };
        if (!o.Sandbox) args.Add("--no-sandbox");
        return Start(o, args);
    }

    /// <summary>Reference mode: libdvdnav on a VIDEO_TS folder or ISO, no sandbox. Packager/verify only.</summary>
    public static HostClient StartDirectory(HostOptions o, string dvdPath) => Start(o, new List<string> { "serve", "--dir", dvdPath });

    private static HostClient Start(HostOptions o, List<string> args)
    {
        var psi = new ProcessStartInfo(o.HostPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.ASCII,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment.Clear();
        psi.Environment["PATH"] = "/usr/bin:/bin";
        Process? p;
        try { p = Process.Start(psi); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { throw new HostException("could not start dvdnav-host: " + e.Message); }
        return new HostClient(p ?? throw new HostException("could not start dvdnav-host")) { Timeout = o.RequestTimeout };
    }

    public TimeSpan Timeout { get; init; }

    public async Task<HostReply> SendAsync(string command, CancellationToken ct = default)
    {
        if (command.Length > 250 || command.Any(c => c < 0x20 || c > 0x7E)) throw new ArgumentException("bad host command");
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_dead || _p.HasExited) throw new HostException("dvdnav-host is not running: " + Tail());
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            string? line;
            try
            {
                await _p.StandardInput.WriteLineAsync(command.AsMemory(), cts.Token).ConfigureAwait(false);
                await _p.StandardInput.FlushAsync(cts.Token).ConfigureAwait(false);
                line = await _stdout.ReadLineAsync(cts.Token).ConfigureAwait(false);
            }
            catch (HostException)
            {
                Kill();
                throw;
            }
            catch (Exception e) when (e is OperationCanceledException or IOException)
            {
                Kill();
                throw new HostException(ct.IsCancellationRequested ? "cancelled" : "dvdnav-host timed out or died: " + Tail());
            }
            if (line is null)
            {
                Kill();
                throw new HostException("dvdnav-host ended: " + Tail());
            }
            return Parse(line);
        }
        finally { _lock.Release(); }
    }

    public HostReply Send(string command) => SendAsync(command).GetAwaiter().GetResult();

    internal static HostReply Parse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 8 });
            var root = doc.RootElement;
            var r = root.GetProperty("r").GetInt32();
            HostState? st = null;
            if (root.TryGetProperty("state", out var s)) st = s.Deserialize<HostState>(Json);
            string? err = root.TryGetProperty("error", out var e) ? e.GetString() : null;
            var fatal = root.TryGetProperty("fatal", out var f);
            if (fatal) err = f.ToString();
            return new HostReply(r, st, err, fatal);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new HostException("bad reply from dvdnav-host");
        }
    }

    private string Tail()
    {
        var s = StdErr;
        return s.Length > 400 ? s[^400..] : s;
    }

    public int? ExitCode => _p.HasExited ? _p.ExitCode : null;

    public void Kill()
    {
        _dead = true;
        try { if (!_p.HasExited) _p.Kill(true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        if (!_dead && !_p.HasExited)
        {
            try
            {
                _p.StandardInput.WriteLine("QUIT");
                _p.StandardInput.Flush();
                if (!_p.WaitForExit(500)) Kill();
            }
            catch (IOException) { Kill(); }
        }
        _dead = true;
        _p.Dispose();
        _lock.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
