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

    private sealed record Job(string? Title, string? Year, string? Label);

    /// <summary>"Title (Year)" from ARM's job.json, else the folder name without its "-jobid" suffix.</summary>
    public static string NameFor(string folder)
    {
        var job = Path.Combine(folder, "job.json");
        if (File.Exists(job) && new FileInfo(job).Length < 65536)
        {
            try
            {
                var j = JsonSerializer.Deserialize<Job>(File.ReadAllText(job), new JsonSerializerOptions(JsonSerializerDefaults.Web));
                if (!string.IsNullOrWhiteSpace(j?.Title))
                    return Pipeline.SafeName(string.IsNullOrWhiteSpace(j.Year) || j.Year == "0000" ? j.Title : $"{j.Title} ({j.Year})");
            }
            catch (JsonException) { }
        }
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
            foreach (var dir in Directory.Exists(_inbox) ? Directory.EnumerateDirectories(_inbox).Order(StringComparer.Ordinal).ToList() : new List<string>())
            {
                if (ct.IsCancellationRequested) break;
                var leaf = Path.GetFileName(dir);
                if (leaf.StartsWith('.')) continue;
                var name = NameFor(dir);
                _log($"new backup: {leaf} -> \"{name}\"");
                try
                {
                    var o = new PackagerOptions { Source = dir, Library = _library, Name = name, Hevc = Hevc, Work = Work };
                    await new Pipeline(o, _tools, _log).ConvertAsync(ct);
                    if (DeleteSourceWhenDone) Directory.Delete(dir, true);
                    else
                    {
                        Directory.CreateDirectory(done);
                        MoveDir(dir, Path.Combine(done, leaf));
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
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
                        try { Directory.Move(dir, Path.Combine(Path.GetDirectoryName(dir)!, "." + leaf + ".failed")); } catch (IOException) { }
                    }
                }
            }
            if (once) return;
            try { await Task.Delay(_interval, ct); } catch (OperationCanceledException) { return; }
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
