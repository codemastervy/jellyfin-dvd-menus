using System.Text;
using DvdMenus.Format.Host;
using DvdMenus.Format.Sidecar;
using DvdMenus.Packager;
using Xunit;

namespace DvdMenus.Packager.Tests;

public class CommandLineTests
{
    [Theory]
    [InlineData("--dryrun")]
    [InlineData("--librari")]
    [InlineData("--walks")] // another command's option
    public void A_misspelt_option_stops_the_conversion(string wrong) =>
        Assert.Contains(wrong, Assert.Throws<UsageException>(() => new CommandLine(new[] { "convert", "/in", "--library", "/m", wrong, "x" })).Message);

    [Fact]
    public void Options_values_and_paths()
    {
        var c = new CommandLine(new[] { "watch", "/inbox", "--library", "/movies", "--once", "--interval", "5" });
        Assert.Equal("/inbox", c.Path);
        Assert.Equal("/movies", c.Need("--library"));
        Assert.True(c.Flag("--once"));
        Assert.Equal(5, c.Int("--interval", 30, 1, 86400));
        Assert.Equal("--odd", new CommandLine(new[] { "check", "--", "--odd" }).Path);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("abc")]
    [InlineData("-3")]
    public void Numbers_out_of_range_are_refused(string v)
    {
        var c = new CommandLine(new[] { "watch", "/inbox", "--interval", v });
        Assert.Throws<UsageException>(() => c.Int("--interval", 30, 1, 86400));
    }

    [Fact]
    public void Missing_or_extra_arguments()
    {
        Assert.Throws<UsageException>(() => new CommandLine(new[] { "convert" }));
        Assert.Throws<UsageException>(() => new CommandLine(new[] { "check", "a", "b" }));
        Assert.Throws<UsageException>(() => new CommandLine(new[] { "convert", "a", "--name" }));
        Assert.Throws<UsageException>(() => new CommandLine(new[] { "delete", "a" }));
        Assert.Throws<UsageException>(() => new CommandLine(new[] { "convert", "a" }).Need("--library"));
    }
}

public sealed class LibraryTests : IDisposable
{
    private readonly string _d = Directory.CreateTempSubdirectory("lib").FullName;

    public void Dispose() => Directory.Delete(_d, true);

    private static Manifest Empty(string discId, params string[] files) => new(1, "test", discId, "NTSC", 720, 480, Array.Empty<string>(),
        files.Select((f, i) => new ManifestTitle(i + 1, 1, i + 1, f, i == 0 ? "main" : "extra", 90000, Array.Empty<ManifestChapter>(),
            Array.Empty<ManifestCell>(), Array.Empty<ManifestStream>(), Array.Empty<ManifestStream>())).ToList(),
        Array.Empty<ManifestClip>(), Array.Empty<ManifestOverlay>());

    private string Package(string name, string discId)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_d, name)).FullName;
        var sc = Path.Combine(dir, name + ".dvdmenu");
        using (var w = SidecarWriter.Create(sc))
        {
            w.Add("ifo/VIDEO_TS.IFO", Encoding.ASCII.GetBytes(new string('x', 5000)));
            w.Add("manifest.json", Empty(discId, name + ".mkv").ToJson());
        }
        File.WriteAllText(Path.Combine(dir, name + ".mkv"), "mkv");
        return sc;
    }

    [Fact]
    public void Discs_of_one_box_set_get_their_own_folders()
    {
        Assert.Equal("Show (2005)", Pipeline.FreeName(_d, "Show (2005)", "aa"));
        Package("Show (2005)", "aa");
        Assert.Equal("Show (2005)", Pipeline.FreeName(_d, "Show (2005)", "aa")); // the same disc again
        Assert.Equal("Show (2005) - Disc 2", Pipeline.FreeName(_d, "Show (2005)", "bb"));
        Package("Show (2005) - Disc 2", "bb");
        Assert.Equal("Show (2005) - Disc 2", Pipeline.FreeName(_d, "Show (2005)", "bb"));
        Assert.Equal("Show (2005) - Disc 3", Pipeline.FreeName(_d, "Show (2005)", "cc"));
        var longName = new string('a', 200);
        Package(Pipeline.FreeName(_d, longName, "aa"), "aa");
        Assert.EndsWith(" - Disc 2", Pipeline.FreeName(_d, longName, "bb"));
    }

    [Fact]
    public void Existing_files_are_found_before_the_work_starts()
    {
        Directory.CreateDirectory(Path.Combine(_d, "M", "extras"));
        File.WriteAllText(Path.Combine(_d, "M", "extras", "Disc title 02.mkv"), "");
        Assert.Equal(new[] { Path.Combine(_d, "M", "extras/Disc title 02.mkv") },
            Pipeline.Conflicts(Path.Combine(_d, "M"), new[] { "M.mkv", "extras/Disc title 02.mkv", "M.dvdmenu" }));
    }

    [Fact]
    public void Check_reports_damage_and_missing_movies()
    {
        var good = Package("Good", "aa");
        var bad = Package("Bad", "bb");
        var gone = Package("Gone", "cc");
        File.Delete(Path.Combine(_d, "Gone", "Gone.mkv"));
        using (var f = new FileStream(bad, FileMode.Open)) { f.Position = 1000; f.WriteByte((byte)'y'); } // one flipped byte in an IFO
        Directory.CreateDirectory(Path.Combine(_d, "Junk"));
        File.WriteAllText(Path.Combine(_d, "Junk", "Junk.dvdmenu"), "not a zip, not a zip, not a zip");
        var r = Checker.Find(_d).Select(f => Checker.Check(f)).ToDictionary(x => Path.GetFileNameWithoutExtension(x.Sidecar));
        Assert.Equal(4, r.Count);
        Assert.Empty(r["Good"].Problems);
        Assert.Equal(new[] { "ifo/VIDEO_TS.IFO is damaged" }, r["Bad"].Problems);
        Assert.Equal(new[] { "Gone.mkv is missing" }, r["Gone"].Problems);
        Assert.Single(r["Junk"].Problems);
        Assert.Equal(new[] { good }, Checker.Find(good));
        Assert.Throws<SourceException>(() => Checker.Find(Path.Combine(_d, "nowhere")));
    }

    [Fact]
    public void Job_json_with_numbers_or_nonsense_never_stops_the_watcher()
    {
        var a = Directory.CreateDirectory(Path.Combine(_d, "Film-3")).FullName;
        File.WriteAllText(Path.Combine(a, "job.json"), "{\"title\":\"Real\",\"year\":1999}");
        Assert.Equal("Real (1999)", Watcher.NameFor(a));
        foreach (var junk in new[] { "[1]", "null", "{\"title\":{}}", "{", "" })
        {
            File.WriteAllText(Path.Combine(a, "job.json"), junk);
            Assert.Equal("Film", Watcher.NameFor(a));
        }
    }

    [Fact]
    public async Task Watch_keeps_going_when_the_inbox_is_away_and_moves_a_broken_backup_aside()
    {
        var log = new List<string>();
        var inbox = Path.Combine(_d, "raw", "inbox");
        await new Watcher(inbox, _d, TimeSpan.FromSeconds(1), new Tools(), log.Add).RunAsync(true, CancellationToken.None);
        Assert.Contains(log, l => l.Contains("cannot read"));
        Directory.CreateDirectory(Path.Combine(inbox, "No Disc-1"));
        await new Watcher(inbox, _d, TimeSpan.FromSeconds(1), new Tools(), log.Add) { Work = Path.Combine(_d, "work") }.RunAsync(true, CancellationToken.None);
        Assert.Contains("VIDEO_TS", File.ReadAllText(Path.Combine(_d, "raw", "dvdmenus-failed", "No Disc-1", "dvd-packager-error.txt")));
    }

    [Fact]
    public async Task Stopping_during_a_conversion_leaves_the_backup_in_the_inbox()
    {
        if (Env.Basic() is not { } disc) return;
        var inbox = Path.Combine(_d, "raw", "inbox");
        var backup = Path.Combine(inbox, "Film-1", "VIDEO_TS");
        Directory.CreateDirectory(backup);
        foreach (var f in Directory.EnumerateFiles(Path.Combine(disc, "VIDEO_TS"))) File.Copy(f, Path.Combine(backup, Path.GetFileName(f)));
        // an "ffmpeg" that never ends, as a long remux would
        var slow = Path.Combine(_d, "slow.sh");
        File.WriteAllText(slow, "#!/bin/sh\nexec sleep 60\n");
        File.SetUnixFileMode(slow, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var cts = new CancellationTokenSource();
        var log = new List<string>();
        var w = new Watcher(inbox, _d, TimeSpan.FromSeconds(1), new Tools { Ffmpeg = slow, Ffprobe = slow }, s => { lock (log) log.Add(s); })
            { Work = Path.Combine(_d, "work") };
        var run = w.RunAsync(false, cts.Token);
        for (var i = 0; i < 200; i++)
        {
            lock (log) if (log.Any(l => l.Contains("main") || l.Contains("title"))) break;
            await Task.Delay(50);
        }
        await Task.Delay(300);
        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(Directory.Exists(backup));
        Assert.False(Directory.Exists(Path.Combine(_d, "raw", "dvdmenus-failed")));
    }

    [Fact]
    public async Task A_missing_tool_is_a_clear_error()
    {
        var e = await Assert.ThrowsAsync<ToolException>(() => new Tools().RunAsync("/no/such/ffmpeg", Array.Empty<string>(), CancellationToken.None));
        Assert.Contains("/no/such/ffmpeg", e.Message);
        Assert.Throws<HostException>(() => HostClient.StartSidecar(new HostOptions { HostPath = "/no/such/host" }, "x"));
    }
}
