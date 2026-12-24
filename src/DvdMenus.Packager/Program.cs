// SPDX-License-Identifier: GPL-2.0-or-later
using System.Runtime.InteropServices;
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
  dvd-packager check   <movies folder | movie.dvdmenu>    find damaged or incomplete packages (changes nothing)
  dvd-packager --version

Environment: FFMPEG_DVD, FFPROBE_DVD, JELLYFIN_FFMPEG, DVDNAV_HOST, DVDPKG_WORK, JELLYFIN_URL, JELLYFIN_API_KEY.
""";

void Log(string s) => Console.Out.WriteLine($"[{DateTime.Now:HH:mm:ss}] {s}");

if (args.Length == 0 || args[0] is "-h" or "--help") { Console.WriteLine(Usage); return 0; }
if (args[0] == "--version") { Console.WriteLine($"dvd-packager {Pipeline.Version}"); return 0; }

CommandLine cl;
try { cl = new CommandLine(args); }
catch (UsageException e) { Console.Error.WriteLine("error: " + e.Message + "\n\n" + Usage); return 2; }

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
// "docker stop": end cleanly, the work folder keeps what is done
using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; cts.Cancel(); });
var tools = new Tools { Log = cl.Flag("--verbose") ? Log : null };

try
{
    switch (cl.Command)
    {
        case "convert":
        {
            var o = new PackagerOptions
            {
                Source = cl.Path, Library = cl.Need("--library"), Name = cl.Need("--name"), DryRun = cl.Flag("--dry-run"), Force = cl.Flag("--force"),
                Hevc = cl.Flag("--hevc"), HevcQuality = cl.Int("--hevc-quality", 22, 1, 51), Mpeg2Clips = !cl.Flag("--no-mpeg2-clips"),
                AllowMapDrift = cl.Flag("--allow-map-drift"), KeepWork = cl.Flag("--keep-work"),
                Work = cl.Get("--work") ?? Environment.GetEnvironmentVariable("DVDPKG_WORK") ?? "/work",
            };
            return await new Pipeline(o, tools, Log).ConvertAsync(cts.Token);
        }
        case "watch":
        {
            var w = new Watcher(cl.Path, cl.Need("--library"), TimeSpan.FromSeconds(cl.Int("--interval", 30, 1, 86400)), tools, Log)
            {
                Hevc = cl.Flag("--hevc"),
                Work = cl.Get("--work") ?? Environment.GetEnvironmentVariable("DVDPKG_WORK") ?? "/work",
            };
            await w.RunAsync(cl.Flag("--once"), cts.Token);
            return 0;
        }
        case "verify":
        {
            var host = Environment.GetEnvironmentVariable("DVDNAV_HOST") ?? "/usr/local/bin/dvdnav-host";
            var v = new Verifier(new HostOptions { HostPath = host, Sandbox = Environment.GetEnvironmentVariable("DVDNAV_HOST_NO_SANDBOX") != "1",
                RequestTimeout = TimeSpan.FromSeconds(10) }, Log);
            var r = v.Run(cl.Need("--source"), cl.Path, cl.Int("--walks", 200, 0, 100000), cl.Int("--seed", 1, 0, int.MaxValue));
            foreach (var m in r.Mismatches) Console.WriteLine(m);
            Console.WriteLine(r.Mismatches.Count == 0 ? "OK: identical on the disc and the .dvdmenu" : "MISMATCH");
            return r.Mismatches.Count == 0 ? 0 : 1;
        }
        case "check":
        {
            int bad = 0, n = 0;
            foreach (var f in Checker.Find(cl.Path))
            {
                n++;
                var r = Checker.Check(f, cts.Token);
                Console.WriteLine($"{(r.Problems.Count == 0 ? "OK      " : "PROBLEM ")} {f}");
                foreach (var p in r.Problems) Console.WriteLine("         " + p);
                if (r.Problems.Count > 0) bad++;
            }
            Console.WriteLine($"{n} disc menu file(s) checked, {bad} with problems");
            return bad == 0 ? 0 : 1;
        }
        default: return 2; // CommandLine only lets the commands above through
    }
}
catch (UsageException e)
{
    Console.Error.WriteLine("error: " + e.Message);
    return 2;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("stopped; run the same command again to continue");
    return 130;
}
catch (Exception e) when (e is ToolException or SourceException or MapException or DvdMenus.Format.Sidecar.SidecarFormatException
                               or DvdMenus.Format.Ifo.IfoFormatException or HostException or IOException or JsonException
                               or UnauthorizedAccessException)
{
    Console.Error.WriteLine("error: " + e.Message);
    return 1;
}
