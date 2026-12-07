// SPDX-License-Identifier: GPL-2.0-or-later
using System.Text.Json;
using DvdMenus.Format.Host;
using DvdMenus.Packager;

const string Usage = """
dvd-packager — turns a DVD backup into a Jellyfin movie folder with its original disc menus.

  dvd-packager convert <VIDEO_TS folder | disc folder | .iso> --library <movies folder> --name "Title (Year)"
                       [--hevc] [--hevc-quality 22] [--no-mpeg2-clips] [--dry-run] [--force] [--allow-map-drift]
                       [--work <folder>] [--keep-work]
  dvd-packager watch   <inbox> --library <movies folder> [--interval 30] [--once] [--hevc]
  dvd-packager verify  <movie.dvdmenu> --source <VIDEO_TS folder | .iso> [--walks 200] [--seed 1]
  dvd-packager --version

Environment: FFMPEG_DVD, FFPROBE_DVD, JELLYFIN_FFMPEG, DVDNAV_HOST, DVDPKG_WORK, JELLYFIN_URL, JELLYFIN_API_KEY.
""";

void Log(string s) => Console.Out.WriteLine($"[{DateTime.Now:HH:mm:ss}] {s}");

if (args.Length == 0 || args[0] is "-h" or "--help") { Console.WriteLine(Usage); return 0; }
if (args[0] == "--version") { Console.WriteLine($"dvd-packager {Pipeline.Version}"); return 0; }

var cmd = args[0];
var positional = new List<string>();
var opts = new Dictionary<string, string?>(StringComparer.Ordinal);
for (var i = 1; i < args.Length; i++)
{
    if (args[i].StartsWith("--", StringComparison.Ordinal))
    {
        var flag = args[i];
        var takesValue = flag is "--library" or "--name" or "--work" or "--source" or "--interval" or "--walks" or "--seed" or "--hevc-quality";
        if (takesValue)
        {
            if (i + 1 >= args.Length) { Console.Error.WriteLine($"{flag} needs a value"); return 2; }
            opts[flag] = args[++i];
        }
        else opts[flag] = null;
    }
    else positional.Add(args[i]);
}
string? Opt(string k) => opts.TryGetValue(k, out var v) ? v : null;
bool Flag(string k) => opts.ContainsKey(k);
int IntOpt(string k, int d) => int.TryParse(Opt(k), out var v) ? v : d;
using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
var tools = new Tools { Log = Flag("--verbose") ? Log : null };

try
{
    switch (cmd)
    {
        case "convert":
        {
            if (positional.Count != 1 || Opt("--library") is null || Opt("--name") is null) { Console.Error.WriteLine(Usage); return 2; }
            var o = new PackagerOptions
            {
                Source = positional[0], Library = Opt("--library")!, Name = Opt("--name")!, DryRun = Flag("--dry-run"), Force = Flag("--force"),
                Hevc = Flag("--hevc"), HevcQuality = IntOpt("--hevc-quality", 22), Mpeg2Clips = !Flag("--no-mpeg2-clips"),
                AllowMapDrift = Flag("--allow-map-drift"), KeepWork = Flag("--keep-work"),
                Work = Opt("--work") ?? Environment.GetEnvironmentVariable("DVDPKG_WORK") ?? "/work",
            };
            return await new Pipeline(o, tools, Log).ConvertAsync(cts.Token);
        }
        case "watch":
        {
            if (positional.Count != 1 || Opt("--library") is null) { Console.Error.WriteLine(Usage); return 2; }
            var w = new Watcher(positional[0], Opt("--library")!, TimeSpan.FromSeconds(IntOpt("--interval", 30)), tools, Log)
            {
                Hevc = Flag("--hevc"),
                Work = Opt("--work") ?? Environment.GetEnvironmentVariable("DVDPKG_WORK") ?? "/work",
            };
            await w.RunAsync(Flag("--once"), cts.Token);
            return 0;
        }
        case "verify":
        {
            if (positional.Count != 1 || Opt("--source") is null) { Console.Error.WriteLine(Usage); return 2; }
            var host = Environment.GetEnvironmentVariable("DVDNAV_HOST") ?? "/usr/local/bin/dvdnav-host";
            var v = new Verifier(new HostOptions { HostPath = host, Sandbox = Environment.GetEnvironmentVariable("DVDNAV_HOST_NO_SANDBOX") != "1",
                RequestTimeout = TimeSpan.FromSeconds(10) }, Log);
            var r = v.Run(Opt("--source")!, positional[0], IntOpt("--walks", 200), IntOpt("--seed", 1));
            foreach (var m in r.Mismatches) Console.WriteLine(m);
            Console.WriteLine(r.Mismatches.Count == 0 ? "OK: identical on the disc and the .dvdmenu" : "MISMATCH");
            return r.Mismatches.Count == 0 ? 0 : 1;
        }
        default:
            Console.Error.WriteLine(Usage);
            return 2;
    }
}
catch (Exception e) when (e is ToolException or SourceException or MapException or DvdMenus.Format.Sidecar.SidecarFormatException
                               or DvdMenus.Format.Ifo.IfoFormatException or HostException or IOException or JsonException)
{
    Console.Error.WriteLine("error: " + e.Message);
    return 1;
}
