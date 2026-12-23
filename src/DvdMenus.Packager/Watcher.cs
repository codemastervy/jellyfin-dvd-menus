// SPDX-License-Identifier: GPL-2.0-or-later
// Polls an inbox for finished DVD backups (folders the ARM patch renamed into place) and converts them.
// Folders starting with '.' are still being written and are ignored. Polling, not inotify: works on NAS shares.
using System.Text.Json;

namespace DvdMenus.Packager;

public sealed class Watcher
{
    private readonly string _inbox;
    private readonly string _library;
    private readonly TimeSpan _interval;
    private readonly Tools _tools;
    private readonly Action<string> _log;

    public bool Hevc { get; init; }
    public string Work { get; init; } = "/work";
    public bool DeleteSourceWhenDone { get; init; } = Environment.GetEnvironmentVariable("DVDPKG_DELETE_SOURCE") == "1";

    public Watcher(string inbox, string library, TimeSpan interval, Tools tools, Action<string> log)
    {
        _inbox = inbox;
        _library = library;
        _interval = interval;
        _tools = tools;
        _log = log;
    }

    private static string? Text(JsonElement job, string name) =>
        job.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null } : null;

    /// <summary>"Title (Year)" from ARM's job.json, else the folder name without its "-jobid" suffix.</summary>
    public static string NameFor(string folder)
    {
        var job = Path.Combine(folder, "job.json");
        try
        {
            if (File.Exists(job) && new FileInfo(job).Length < 65536)
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(job));
                if (doc.RootElement.ValueKind == JsonValueKind.Object && Text(doc.RootElement, "title") is { } title && !string.IsNullOrWhiteSpace(title))
                {
                    var year = Text(doc.RootElement, "year");
                    return Pipeline.SafeName(string.IsNullOrWhiteSpace(year) || year is "0000" or "0" ? title : $"{title} ({year})");
                }
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        var n = Path.GetFileName(folder);
        var dash = n.LastIndexOf('-');
        if (dash > 0 && n[(dash + 1)..].All(char.IsAsciiLetterOrDigit)) n = n[..dash];
        return Pipeline.SafeName(n);
    }

    public async Task RunAsync(bool once, CancellationToken ct)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(_inbox).TrimEnd('/'))!;
        var done = Path.Combine(parent, "dvdmenus-done");
        var failed = Path.Combine(parent, "dvdmenus-failed");
        _log($"watching {_inbox} every {_interval.TotalSeconds:0} s");
        while (!ct.IsCancellationRequested)
        {
            foreach (var dir in Inbox())
            {
                if (ct.IsCancellationRequested) break;
                var leaf = Path.GetFileName(dir);
                if (leaf.StartsWith('.') || _skip.Contains(leaf)) continue;
                try
                {
                    string name;
                    using (var src = DvdSource.FromPath(dir)) name = Pipeline.FreeName(_library, NameFor(dir), src.DiscId());
                    _log($"new backup: {leaf} -> \"{name}\"");
                    var o = new PackagerOptions { Source = dir, Library = _library, Name = name, Hevc = Hevc, Work = Work };
                    await new Pipeline(o, _tools, _log).ConvertAsync(ct);
                    if (DeleteSourceWhenDone) Directory.Delete(dir, true);
                    else
                    {
                        Directory.CreateDirectory(done);
                        MoveDir(dir, Path.Combine(done, leaf));
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    _log($"stopped during {leaf}: it stays in the inbox and continues at the next start");
                    return;
                }
                catch (Exception e)
                {
                    _log($"FAILED {leaf}: {e.Message}");
                    Directory.CreateDirectory(failed);
                    var to = Path.Combine(failed, leaf);
                    try
                    {
                        MoveDir(dir, to);
                        await File.WriteAllTextAsync(Path.Combine(to, "dvd-packager-error.txt"), e.ToString(), CancellationToken.None);
                    }
                    catch (Exception io) when (io is IOException or UnauthorizedAccessException)
                    {
                        // never retry it in a loop: mark it so the next scans skip it
                        _log($"could not move {leaf} to failed: {io.Message}");
                        try { Directory.Move(dir, Path.Combine(Path.GetDirectoryName(dir)!, "." + leaf + ".failed")); }
                        catch (Exception again) when (again is IOException or UnauthorizedAccessException) { _skip.Add(leaf); }
                    }
                }
            }
            if (once) return;
            try { await Task.Delay(_interval, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private readonly HashSet<string> _skip = new(StringComparer.Ordinal);
    private bool _inboxLost;

    /// <summary>The folders waiting. A share that is away for a while is reported once, not fatal.</summary>
    private List<string> Inbox()
    {
        try
        {
            var l = Directory.EnumerateDirectories(_inbox).Order(StringComparer.Ordinal).ToList();
            if (_inboxLost) _log($"{_inbox} is back");
            _inboxLost = false;
            return l;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!_inboxLost) _log($"cannot read {_inbox} ({e.Message}); trying again every {_interval.TotalSeconds:0} s");
            _inboxLost = true;
            return new List<string>();
        }
    }

    /// <summary>Rename; across file systems (separate mounts) copy then delete.</summary>
    internal static void MoveDir(string from, string to)
    {
        if (Directory.Exists(to)) to += "-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        try
        {
            Directory.Move(from, to);
            return;
        }
        catch (IOException) when (Directory.Exists(from) && !Directory.Exists(to))
        {
            // EXDEV: different mounts
        }
        CopyDir(from, to + ".part");
        Directory.Move(to + ".part", to);
        Directory.Delete(from, true);
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var f in Directory.EnumerateFiles(from)) File.Copy(f, Path.Combine(to, Path.GetFileName(f)), true);
        foreach (var d in Directory.EnumerateDirectories(from))
            if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0) CopyDir(d, Path.Combine(to, Path.GetFileName(d)));
    }
}
