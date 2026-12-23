// SPDX-License-Identifier: GPL-2.0-or-later
// ffmpeg/ffprobe invocations. Always argv arrays (never a shell), always with a timeout.
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DvdMenus.Packager;

public sealed class ToolException : Exception
{
    public ToolException(string message) : base(message) { }
}

public sealed record ProbeStream(int Index, string Type, string Codec, int? DvdId, string? Language);

public sealed record ProbeChapter(long Start90k, long End90k);

public sealed record ProbeResult(IReadOnlyList<ProbeStream> Streams, IReadOnlyList<ProbeChapter> Chapters, long Duration90k);

public sealed class Tools
{
    public string Ffmpeg { get; init; } = Environment.GetEnvironmentVariable("FFMPEG_DVD") ?? "ffmpeg";
    public string Ffprobe { get; init; } = Environment.GetEnvironmentVariable("FFPROBE_DVD") ?? "ffprobe";
    /// <summary>jellyfin-ffmpeg, for the optional QSV HEVC encode.</summary>
    public string JellyfinFfmpeg { get; init; } = Environment.GetEnvironmentVariable("JELLYFIN_FFMPEG") ?? "/usr/lib/jellyfin-ffmpeg/ffmpeg";
    public TimeSpan Timeout { get; init; } = TimeSpan.FromHours(6);
    public Action<string>? Log { get; init; }

    public static string Inv(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    public static string Seconds(long t90k) => Inv(t90k / 90000.0);

    public async Task<string> RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct, bool captureStdout = false)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Log?.Invoke("$ " + exe + " " + string.Join(' ', args.Select(a => a.Contains(' ') ? $"'{a}'" : a)));
        Process? started;
        try { started = Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception e) { throw new ToolException($"cannot start {exe}: {e.Message}"); }
        using var p = started ?? throw new ToolException($"cannot start {exe}");
        p.StandardInput.Close();
        var err = new StringBuilder();
        var stdout = new StringBuilder();
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (err) { err.AppendLine(e.Data); if (err.Length > 64_000) err.Remove(0, 32_000); } };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null && captureStdout) lock (stdout) stdout.AppendLine(e.Data); };
        p.BeginErrorReadLine();
        p.BeginOutputReadLine();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Timeout);
        try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested(); // stopped by the user or the container: not a failure of the disc
            throw new ToolException($"{Path.GetFileName(exe)} timed out after {Timeout.TotalHours:0.#} hours");
        }
        p.WaitForExit();
        if (p.ExitCode != 0)
        {
            string tail;
            lock (err) tail = err.Length > 3000 ? err.ToString()[^3000..] : err.ToString();
            throw new ToolException($"{Path.GetFileName(exe)} failed ({p.ExitCode}):\n{tail}");
        }
        lock (stdout) return stdout.ToString();
    }

    public async Task<bool> HasDvdVideoAsync(CancellationToken ct)
    {
        try { return (await RunAsync(Ffmpeg, new[] { "-hide_banner", "-demuxers" }, ct, true)).Contains(" dvdvideo ", StringComparison.Ordinal); }
        catch (ToolException) { return false; }
    }

    // ------------------------------------------------------------------ argument builders (unit tested)

    public static List<string> DvdInput(string disc, int? title = null, (int Lu, int Vts, int Pgc)? menu = null, bool preindex = false,
        (int First, int Last)? chapters = null)
    {
        var a = new List<string> { "-hide_banner", "-nostdin", "-y", "-f", "dvdvideo" };
        if (title is int t) a.AddRange(new[] { "-title", t.ToString(CultureInfo.InvariantCulture), "-angle", "1", "-trim", "0" });
        if (chapters is var (first, last))
            a.AddRange(new[] { "-chapter_start", first.ToString(CultureInfo.InvariantCulture), "-chapter_end", last.ToString(CultureInfo.InvariantCulture) });
        if (menu is var (lu, vts, pgc))
            a.AddRange(new[] { "-menu", "1", "-menu_lu", lu.ToString(CultureInfo.InvariantCulture), "-menu_vts", vts.ToString(CultureInfo.InvariantCulture),
                               "-pgc", pgc.ToString(CultureInfo.InvariantCulture), "-pg", "1" });
        if (preindex) a.AddRange(new[] { "-preindex", "1" });
        a.AddRange(new[] { "-i", disc });
        return a;
    }

    /// <summary>Lossless title remux: every stream, chapters, languages from the disc.</summary>
    public static List<string> TitleRemux(string disc, int ttn, string output, (int First, int Last)? chapters = null)
    {
        var a = DvdInput(disc, title: ttn, preindex: true, chapters: chapters);
        a.AddRange(new[] { "-map", "0", "-c", "copy", "-map_chapters", "0", "-f", "matroska", output });
        return a;
    }

    /// <summary>Joins title pieces losslessly (concat demuxer) and writes the disc's chapter marks.</summary>
    public static List<string> JoinPieces(string list, string metadata, string output) => new()
    {
        "-hide_banner", "-nostdin", "-y", "-f", "concat", "-safe", "0", "-i", list, "-f", "ffmetadata", "-i", metadata,
        "-map", "0", "-map_metadata", "0", "-map_chapters", "1", "-c", "copy", "-f", "matroska", output,
    };

    /// <summary>A concat demuxer list; paths are the packager's own work files, quoted for the concat syntax.</summary>
    public static string ConcatList(IEnumerable<string> files) =>
        "ffconcat version 1.0\n" + string.Concat(files.Select(f => "file '" + f.Replace("'", "'\\''", StringComparison.Ordinal) + "'\n"));

    /// <summary>A menu PGC as H.264/AAC MP4 with a key frame at every cell start.</summary>
    public static List<string> MenuH264(string disc, int lu, int vts, int pgc, IReadOnlyList<long> cellStarts90k, bool hasAudio, string output)
    {
        var a = DvdInput(disc, menu: (lu, vts, pgc));
        a.AddRange(new[] { "-map", "0:v:0" });
        if (hasAudio) a.AddRange(new[] { "-map", "0:a:0?" });
        a.AddRange(new[]
        {
            "-vf", "bwdif=mode=send_frame:parity=auto:deint=interlaced",
            "-c:v", "libx264", "-preset", "slow", "-crf", "16", "-pix_fmt", "yuv420p", "-profile:v", "high",
        });
        if (cellStarts90k.Count > 1) a.AddRange(new[] { "-force_key_frames", string.Join(',', cellStarts90k.Select(Seconds)) });
        if (hasAudio) a.AddRange(new[] { "-c:a", "aac", "-b:a", "256k" });
        a.AddRange(new[] { "-movflags", "+faststart", "-f", "mp4", output });
        return a;
    }

    /// <summary>The menu PGC untouched (MPEG-2 PS), for clients with a hardware MPEG-2 decoder.</summary>
    public static List<string> MenuMpeg2(string disc, int lu, int vts, int pgc, string output)
    {
        var a = DvdInput(disc, menu: (lu, vts, pgc));
        a.AddRange(new[] { "-map", "0:v:0", "-map", "0:a?", "-c", "copy", "-f", "dvd", output });
        return a;
    }

    /// <summary>Optional QSV HEVC re-encode of the video stream with jellyfin-ffmpeg; audio, subtitles and chapters copied.</summary>
    public static List<string> HevcQsv(string input, string output, int quality = 22, string preset = "slower") => new()
    {
        "-hide_banner", "-nostdin", "-y",
        "-init_hw_device", "qsv=hw:/dev/dri/renderD128", "-filter_hw_device", "hw",
        "-i", input,
        "-map", "0", "-c", "copy", "-map_chapters", "0",
        "-vf:v:0", "hwupload=extra_hw_frames=64,format=qsv,deinterlace_qsv=mode=advanced",
        "-c:v:0", "hevc_qsv", "-global_quality", quality.ToString(CultureInfo.InvariantCulture), "-preset", preset,
        "-f", "matroska", output,
    };

    public async Task<ProbeResult> ProbeAsync(IReadOnlyList<string> inputArgs, CancellationToken ct)
    {
        var a = new List<string> { "-v", "error", "-of", "json", "-show_streams", "-show_chapters", "-show_format" };
        a.AddRange(inputArgs.Where(x => x is not ("-hide_banner" or "-nostdin" or "-y")));
        return ParseProbe(await RunAsync(Ffprobe, a, ct, true));
    }

    internal static ProbeResult ParseProbe(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var streams = new List<ProbeStream>();
        if (root.TryGetProperty("streams", out var ss))
            foreach (var s in ss.EnumerateArray())
            {
                int? id = null;
                if (s.TryGetProperty("id", out var idp) && idp.GetString() is { } ids && ids.StartsWith("0x", StringComparison.Ordinal)
                    && int.TryParse(ids[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)) id = v;
                string? lang = null;
                if (s.TryGetProperty("tags", out var tags) && tags.TryGetProperty("language", out var l)) lang = l.GetString();
                streams.Add(new ProbeStream(s.GetProperty("index").GetInt32(), s.GetProperty("codec_type").GetString() ?? "",
                    s.TryGetProperty("codec_name", out var cn) ? cn.GetString() ?? "" : "", id, lang));
            }
        var chapters = new List<ProbeChapter>();
        if (root.TryGetProperty("chapters", out var cs))
            foreach (var c in cs.EnumerateArray())
                chapters.Add(new ProbeChapter(Ticks(c.GetProperty("start_time").GetString()), Ticks(c.GetProperty("end_time").GetString())));
        long dur = 0;
        if (root.TryGetProperty("format", out var f) && f.TryGetProperty("duration", out var d)) dur = Ticks(d.GetString());
        return new ProbeResult(streams, chapters, dur);
    }

    private static long Ticks(string? s) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (long)Math.Round(v * 90000) : 0;
}
