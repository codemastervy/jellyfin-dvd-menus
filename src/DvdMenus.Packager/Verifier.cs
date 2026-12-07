// SPDX-License-Identifier: GPL-2.0-or-later
// Local fidelity mode: the same libdvdnav, once on your original VIDEO_TS/ISO and once on the .dvdmenu
// (skeleton title VOBs). Every step of every path must give an identical state.
using System.Text.Json;
using DvdMenus.Format.Host;

namespace DvdMenus.Packager;

public sealed record VerifyResult(int Paths, int Steps, IReadOnlyList<string> Mismatches);

public sealed class Verifier
{
    private readonly HostOptions _host;
    private readonly Action<string> _log;

    public Verifier(HostOptions host, Action<string> log)
    {
        _host = host;
        _log = log;
    }

    public static List<List<string>> RandomWalks(int count, int length, int seed)
    {
        var rng = new Random(seed);
        string[] keys = { "KEY up", "KEY down", "KEY left", "KEY right", "KEY enter", "ADVANCE 999999999999", "STILLDONE", "MENU root", "MENU escape", "MENU title" };
        var list = new List<List<string>>();
        for (var i = 0; i < count; i++)
        {
            var p = new List<string> { "RUN" };
            for (var k = 0; k < length; k++) p.Add(keys[rng.Next(keys.Length)]);
            list.Add(p);
        }
        return list;
    }

    private static List<string> Trace(Func<HostClient> start, IReadOnlyList<string> path)
    {
        var lines = new List<string>();
        try
        {
            using var h = start();
            lines.Add(Line(h.Send("INIT")));
            foreach (var c in path)
            {
                var r = h.Send(c);
                lines.Add(c + " => " + Line(r));
                if (r.Fatal || r.State?.Phase is "stop" or "error") break;
            }
        }
        catch (HostException e)
        {
            lines.Add("host error: " + e.Message.Split('\n')[0]);
        }
        return lines;
    }

    private static string Line(HostReply r) => JsonSerializer.Serialize(r);

    public VerifyResult Run(string source, string sidecar, int randomWalks = 200, int seed = 1)
    {
        HostClient Ref() => HostClient.StartDirectory(_host, source);
        HostClient Side() => HostClient.StartSidecar(_host, sidecar);
        var ex = new Explorer(Side) { MaxRuns = 1500 };
        ex.Run();
        var paths = ex.Executed.Select(p => p.ToList()).Concat(RandomWalks(randomWalks, 25, seed)).ToList();
        var mismatches = new List<string>();
        var steps = 0;
        foreach (var p in paths)
        {
            var a = Trace(Ref, p);
            var b = Trace(Side, p);
            steps += a.Count;
            if (a.SequenceEqual(b)) continue;
            var i = Enumerable.Range(0, Math.Min(a.Count, b.Count)).FirstOrDefault(k => a[k] != b[k], Math.Min(a.Count, b.Count));
            mismatches.Add($"path [{string.Join(", ", p)}] step {i}:\n  disc:     {(i < a.Count ? a[i] : "(end)")}\n  dvdmenu:  {(i < b.Count ? b[i] : "(end)")}");
            if (mismatches.Count >= 20) break;
        }
        _log($"verify: {paths.Count} paths, {steps} steps, {mismatches.Count} mismatches");
        return new VerifyResult(paths.Count, steps, mismatches);
    }
}
