// SPDX-License-Identifier: GPL-2.0-or-later
// Finds the titles a viewer can reach, by driving the real libdvdnav (dvdnav-host) through every
// button breadth-first. Each path is replayed in a fresh host, so a misbehaving disc cannot poison later runs.
using DvdMenus.Format.Host;

namespace DvdMenus.Packager;

public sealed record ReachedTitle(int Ttn, int Vts, bool BeforeAnyButton, IReadOnlyList<string> Path);

public sealed record ExploreResult(IReadOnlyList<ReachedTitle> Titles, int Runs, bool Truncated, IReadOnlyList<string> Problems);

public sealed class Explorer
{
    private const string ToEnd = "ADVANCE 999999999999";
    private readonly Func<HostClient> _start;
    public int MaxRuns { get; init; } = 3000;
    public int MaxDepth { get; init; } = 40;
    /// <summary>
    /// How many different register (GPRM) states one place may be explored with. Discs use GPRMs for real logic
    /// (e.g. "play the next episode"), so more than one is needed, but counters must not make the walk endless.
    /// </summary>
    public int VariantsPerPlace { get; init; } = 4;

    public Explorer(Func<HostClient> start) => _start = start;

    /// <summary>Every path that was run, in order (used by verify to replay them on another disc copy).</summary>
    public List<IReadOnlyList<string>> Executed { get; } = new();

    private HostState? Replay(IReadOnlyList<string> path, List<string> problems)
    {
        using var h = _start();
        try
        {
            var r = h.Send("INIT");
            HostState? st = r.State;
            foreach (var c in path)
            {
                r = h.Send(c);
                if (r.Fatal || r.State is null) { problems.Add($"{string.Join(" | ", path)}: {r.Error}"); return null; }
                st = r.State;
                if (st.Phase == "error") { problems.Add($"{string.Join(" | ", path)}: {st.Error}"); return null; }
            }
            return st;
        }
        catch (HostException e)
        {
            problems.Add($"{string.Join(" | ", path)}: {e.Message}");
            return null;
        }
    }

    public ExploreResult Run()
    {
        var problems = new List<string>();
        var titles = new Dictionary<int, ReachedTitle>();
        var seen = new HashSet<string>();
        var variants = new Dictionary<string, int>();
        var queue = new Queue<List<string>>();
        queue.Enqueue(new List<string> { "RUN" });
        var runs = 0;
        var truncated = false;
        while (queue.Count > 0)
        {
            if (runs >= MaxRuns) { truncated = true; break; }
            var path = queue.Dequeue();
            runs++;
            Executed.Add(path);
            var st = Replay(path, problems);
            if (st is null || st.Phase == "stop") continue;
            var place = st.Place + "/" + (st.Still >= 0 ? "s" : "") + (st.Buttons?.N ?? 0);
            if (!seen.Add(place + "|" + st.Registers)) continue;
            variants[place] = variants.GetValueOrDefault(place) + 1;
            if (variants[place] > VariantsPerPlace) continue;
            if (path.Count >= MaxDepth) { truncated = true; continue; }
            var anyButton = path.Any(p => p.StartsWith("ACTIVATE", StringComparison.Ordinal));
            if (st.InTitle)
            {
                if (st.Title > 0 && !titles.ContainsKey(st.Title))
                    titles[st.Title] = new ReachedTitle(st.Title, st.Vts, !anyButton, path);
                queue.Enqueue(new List<string>(path) { ToEnd });
                continue;
            }
            if (st.Phase == "still")
            {
                // a timed or infinite still: the timeout path, and any buttons on it
                queue.Enqueue(new List<string>(path) { "STILLDONE" });
            }
            else if (st.Buttons is null || st.Buttons.N == 0)
            {
                queue.Enqueue(new List<string>(path) { ToEnd });
            }
            if (st.Buttons is { N: > 0 } b)
            {
                for (var i = 1; i <= b.N; i++) queue.Enqueue(new List<string>(path) { $"ACTIVATE {i}" });
                // motion menus without a still can also time out into something else
                if (st.Phase != "still") queue.Enqueue(new List<string>(path) { ToEnd });
            }
        }
        return new ExploreResult(titles.Values.OrderBy(t => t.Ttn).ToList(), runs, truncated, problems);
    }
}
