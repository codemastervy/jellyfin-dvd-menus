using DvdMenus.Format.Host;
using DvdMenus.Format.Ifo;
using DvdMenus.Format.Sidecar;
using DvdMenus.Packager;
using Jellyfin.Plugin.DvdMenus.Injection;
using Jellyfin.Plugin.DvdMenus.Sessions;
using Xunit;

namespace Jellyfin.Plugin.DvdMenus.Tests;

/// <summary>Records what the session asks Jellyfin to do; every title resolves to a fake item.</summary>
internal sealed class FakeBridge : IPlaybackBridge
{
    public readonly List<string> Calls = new();
    public static Guid ItemOf(int ttn) => new($"00000000-0000-0000-0000-0000000000{ttn:00}");

    public PlayDto? Resolve(DiscSession s, PlayTarget t) =>
        new(ItemOf(t.Title.Ttn).ToString("N"), null, StateMapper.ToTicks(t.Mkv90k), StateMapper.ToTicks(t.Title.Duration), t.AudioOrder,
            t.SubtitleOrder ?? -1, t.Title.Ttn, StateMapper.SyncPoints(t.Title));

    public Task StartAsync(DiscSession s, PlayDto play)
    {
        Calls.Add($"play {play.Ttn} @{play.StartTicks / 10000} audio {play.AudioStreamIndex}");
        return Task.CompletedTask;
    }

    public Task StopAsync(DiscSession s)
    {
        Calls.Add("stop");
        return Task.CompletedTask;
    }
}

/// <summary>A sidecar + manifest of the CI test disc, built with the packager's own code (no ffmpeg needed).</summary>
internal sealed class TestDisc : IDisposable
{
    public readonly string Dir = Directory.CreateTempSubdirectory("dvdm").FullName;
    public readonly string Sidecar;
    public readonly Manifest Manifest;

    private TestDisc(string sidecar, Manifest m)
    {
        Sidecar = sidecar;
        Manifest = m;
    }

    public static string? Host => Environment.GetEnvironmentVariable("DVDMENUS_HOST");
    public static bool Sandbox => Environment.GetEnvironmentVariable("DVDMENUS_HOST_SANDBOX") == "1";

    public static TestDisc? Open(string disc = "basic")
    {
        var root = Environment.GetEnvironmentVariable("DVDMENUS_TESTDISCS");
        if (root is null || Host is null) return null;
        var path = Path.Combine(root, disc);
        if (!Directory.Exists(path))
        {
            // CI builds every disc; locally only some may exist
            if (Environment.GetEnvironmentVariable("CI") == "true") throw new DirectoryNotFoundException(path);
            return null;
        }
        var src = DvdSource.FromPath(path);
        var dir = Directory.CreateTempSubdirectory("dvdm").FullName;
        var sidecar = Path.Combine(dir, "Test.dvdmenu");
        using (var w = SidecarWriter.Create(sidecar)) Pipeline.WriteNavEntries(src, w);
        var vmg = (VmgIfo)IfoFile.Parse(src.ReadAll("VIDEO_TS.IFO"));
        var sets = new Dictionary<int, VtsIfo>();
        for (var v = 1; v <= vmg.TitleSetCount; v++) sets[v] = (VtsIfo)IfoFile.Parse(src.ReadAll($"VTS_{v:00}_0.IFO"));
        var titles = new List<ManifestTitle>();
        foreach (var t in vmg.Titles)
        {
            var vts = sets[t.TitleSet];
            var (cells, chapters, dur) = TitleMapper.Map(vts, t.VtsTitle);
            var audio = vts.Audio.Select((a, i) => new ManifestStream(i, a.Language, i)).ToArray();
            var subs = vts.Subpictures.Select((a, i) => new ManifestStream(i, a.Language, i)).ToArray();
            titles.Add(new ManifestTitle(t.Number, t.TitleSet, t.VtsTitle, t.Number == 1 ? "Test.mkv" : $"extras/Disc title {t.Number:00}.mkv",
                t.Number == 1 ? "main" : "extra", dur, chapters, cells, audio, subs));
        }
        var clips = new List<ManifestClip>();
        var overlays = new List<ManifestOverlay>();
        var frameH = vmg.TitleSetCount > 0 ? sets[1].Video.Height : 480;
        var ifos = new List<(IfoFile, int)> { (vmg, 0) };
        ifos.AddRange(sets.Select(kv => ((IfoFile)kv.Value, kv.Key)));
        foreach (var (ifo, v) in ifos)
            foreach (var m in MenuExtractor.MenuPgcs(ifo, v))
            {
                clips.Add(new ManifestClip(m.ClipId, m.Domain, m.Vts, m.Lang, m.Entry.Number, $"clips/h/{m.ClipId}.mp4", null,
                    m.Pgc.PlaybackTime.Ticks90k, m.Pgc.StillTime, m.Loops, m.Cells, m.Aspect));
                var vob = MenuExtractor.MenuVob(v);
                if (!src.Has(vob)) continue;
                using var s = src.Open(vob);
                overlays.AddRange(MenuExtractor.Overlays(m, s, src.Length(vob), 720, frameH).Overlays);
            }
        var langs = vmg.MenuUnits.Select(u => u.Language).Concat(sets.Values.SelectMany(x => x.MenuUnits.Select(u => u.Language))).Distinct().ToList();
        var manifest = new Manifest(1, "test", src.DiscId(), frameH == 576 ? "PAL" : "NTSC", 720, frameH, langs, titles, clips, overlays);
        manifest.Validate(null);
        src.Dispose();
        return new TestDisc(sidecar, manifest);
    }

    public async Task<(DiscSession S, FakeBridge B)> StartAsync(bool skipWarnings = false, string client = "web", string lang = "en")
    {
        var b = new FakeBridge();
        var host = HostClient.StartSidecar(new HostOptions { HostPath = Host!, Sandbox = Sandbox }, Sidecar);
        var s = new DiscSession(Guid.NewGuid(), "dev", FakeBridge.ItemOf(1), Sidecar, Manifest, host,
            new SessionOptions(lang, lang, lang, skipWarnings, client), b) { JellyfinSessionId = "jf" };
        await s.StartAsync();
        return (s, b);
    }

    public void Dispose() => Directory.Delete(Dir, true);
}

public class SessionTests
{
    private static long Ticks(double seconds) => (long)(seconds * 10_000_000);

    [Fact]
    public async Task Warning_still_then_root_menu_with_highlights()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var (s, _) = await d.StartAsync();
        await using var _s = s;
        // the warning: a 3 s clip, then a 3 s still on its last frame
        Assert.Equal("menu", s.Current.Mode);
        var w = s.Current.Menu!;
        Assert.Equal("vmgm-0-1-1", w.ClipId);
        Assert.Equal(-1, w.Still);
        Assert.Empty(w.Buttons);
        Assert.Equal(w.CellEnd, w.NextSync);
        var st = await s.MenuTickAsync(w.NextSync!.Value);
        Assert.Equal(3, st.Menu!.Still);
        Assert.Null(st.Menu.NextSync);
        st = await s.StillDoneAsync();
        Assert.Equal("menu", st.Mode);
        var m = st.Menu!;
        Assert.Equal("vtsm-1-1-1", m.ClipId);
        Assert.Equal(4, m.Buttons.Count);
        Assert.Equal(1, m.Highlighted);
        Assert.Equal(-1, m.Still); // the menu's cell plays, then holds as an infinite still
        Assert.Equal(m.CellEnd, m.NextSync);
        var held = await s.MenuTickAsync(m.CellEnd);
        Assert.Equal(255, held.Menu!.Still);
        Assert.Equal(4, held.Menu.Buttons.Count);
        Assert.All(m.Buttons, b => Assert.NotNull(b.Select));
        Assert.NotNull(m.Base);
        Assert.StartsWith($"DvdMenus/Assets/{FakeBridge.ItemOf(1):N}/overlays/vtsm-1-1-1/", m.Buttons[0].Select);
        st = await s.KeyAsync("down", null);
        Assert.Equal(2, st.Menu!.Highlighted);
    }

    [Fact]
    public async Task Skip_warnings_goes_straight_to_the_menu()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var (s, _) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        Assert.Equal("vtsm-1-1-1", s.Current.Menu!.ClipId);
    }

    [Fact]
    public async Task Play_hands_off_then_end_of_title_returns_to_the_disc_menu()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var (s, b) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        var st = await s.ButtonAsync(1, true, null);
        Assert.Equal("play", st.Mode);
        Assert.Equal(1, st.Play!.Ttn);
        Assert.Equal(0, st.Play.StartTicks);
        Assert.Equal(new[] { "play 1 @0 audio 0" }, b.Calls);
        var item = FakeBridge.ItemOf(1);
        st = await s.ProgressAsync(item, Ticks(1), false, false);
        Assert.Equal("play", st.Mode);
        st = await s.EndedAsync(item);
        Assert.Equal("menu", st.Mode);
        Assert.DoesNotContain("stop", b.Calls);
    }

    [Fact]
    public async Task Stop_mid_title_is_menu_with_exact_resume()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var (s, b) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        await s.ButtonAsync(1, true, null);
        var item = FakeBridge.ItemOf(1);
        await s.ProgressAsync(item, Ticks(2), false, false);
        var st = await s.StoppedAsync(item, Ticks(4.5));
        Assert.Equal("menu", st.Mode);
        Assert.Equal("vtsm-1-1-1", st.Menu!.ClipId);
        st = await s.MenuAsync("resume");
        Assert.Equal("play", st.Mode);
        Assert.Equal(Ticks(4.5), st.Play!.StartTicks);
        Assert.Equal("play 1 @4500 audio 0", b.Calls[^1]);
    }

    [Fact]
    public async Task Audio_menu_choice_reaches_the_movie()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var (s, b) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        var st = await s.ButtonAsync(3, true, null); // Audio
        Assert.Equal("menu", st.Mode);
        Assert.Equal(2, st.Menu!.Buttons.Count);
        st = await s.ButtonAsync(2, true, null); // German
        Assert.Equal("vtsm-1-1-1", st.Menu!.ClipId);
        st = await s.ButtonAsync(1, true, null); // Play
        Assert.Equal(1, st.Play!.AudioStreamIndex);
        Assert.Equal("play 1 @0 audio 1", b.Calls[^1]);
    }

    [Theory]
    [InlineData("tv")]
    [InlineData("web")]
    public async Task Extras_after_the_movie_ended(string client)
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var (s, _) = await d.StartAsync(skipWarnings: true, client: client);
        await using var _s = s;
        var st = await s.ButtonAsync(1, true, null);
        Assert.Equal("play", st.Mode);
        st = await s.EndedAsync(FakeBridge.ItemOf(1));
        // the title's end command is "CallSS VTSM menu 7" (dvdauthor's "call menu" = the chapter menu): Scenes
        Assert.Equal("vtsm-1-1-2", st.Menu!.ClipId);
        st = await s.ButtonAsync(4, true, null); // Scenes "back", straight away while the clip is at its start
        Assert.Equal("vtsm-1-1-1", st.Menu!.ClipId);
        st = await s.ButtonAsync(4, true, null); // root "extras"
        Assert.Equal("play", st.Mode);
        Assert.Equal(2, st.Play!.Ttn);
    }

    [Fact]
    public async Task Extras_button_plays_the_extra_title()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var (s, _) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        var st = await s.ButtonAsync(4, true, null);
        Assert.Equal("play", st.Mode);
        Assert.Equal(2, st.Play!.Ttn);
        Assert.Equal(FakeBridge.ItemOf(2).ToString("N"), st.Play.ItemId);
    }

    [Fact]
    public async Task Cell_command_runs_on_normal_play_but_not_when_seeking_past_it()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var item = FakeBridge.ItemOf(1);
        var (a, _) = await d.StartAsync(skipWarnings: true);
        await using (a)
        {
            await a.ButtonAsync(1, true, null);
            for (var t = 1; t <= 7; t++) await a.ProgressAsync(item, Ticks(t), false, false);
            Assert.Equal(5, a.Host!.Gprm[2]);
        }
        var (b, _) = await d.StartAsync(skipWarnings: true);
        await using (b)
        {
            await b.ButtonAsync(1, true, null);
            await b.ProgressAsync(item, Ticks(1), false, false);
            await b.ProgressAsync(item, Ticks(7), false, true); // the viewer jumped
            Assert.Equal(0, b.Host!.Gprm[2]);
            Assert.Equal("play", b.Current.Mode);
        }
    }

    [Fact]
    public async Task Drift_without_a_seek_flag_is_detected_and_re_anchored()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var item = FakeBridge.ItemOf(1);
        var (s, _) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        await s.ButtonAsync(1, true, null);
        await s.ProgressAsync(item, Ticks(0.5), false, false);
        await s.ProgressAsync(item, Ticks(7), false, false); // 6.5 s later "instantly": a hidden seek
        Assert.Equal(0, s.Host!.Gprm[2]);
        Assert.Equal(3, s.Host.Cell);
    }

    [Fact]
    public async Task Motion_menu_ticks_follow_the_client_clip()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var (s, _) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        var st = await s.ButtonAsync(2, true, null); // Scenes: a looping motion menu
        Assert.Equal("menu", st.Mode);
        Assert.True(st.Menu!.Loop);
        Assert.NotNull(st.Menu.NextSync);
        var v = st.Version;
        st = await s.MenuTickAsync(st.Menu.ClipDuration + 1);
        Assert.True(st.Version > v);
        Assert.Equal("menu", st.Mode);
        Assert.Equal(st.Menu!.ClipId, s.Current.Menu!.ClipId);
    }

    [Fact]
    public async Task A_killed_helper_only_ends_its_session()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var (s, _) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        var host = typeof(DiscSession).GetField("_host", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(s) as HostClient;
        host!.Kill();
        var st = await s.KeyAsync("down", null);
        Assert.Equal("error", st.Mode);
        st = await s.KeyAsync("down", null);
        Assert.Equal("error", st.Mode);
    }

    [Fact]
    public async Task Long_poll_returns_on_change_or_timeout()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var (s, _) = await d.StartAsync();
        await using var _s = s;
        var v = s.Current.Version;
        var t0 = DateTime.UtcNow;
        var same = await s.WaitAsync(v, TimeSpan.FromMilliseconds(300), CancellationToken.None);
        Assert.Equal(v, same.Version);
        Assert.True(DateTime.UtcNow - t0 >= TimeSpan.FromMilliseconds(250));
        var wait = s.WaitAsync(v, TimeSpan.FromSeconds(10), CancellationToken.None);
        await s.MenuTickAsync(s.Current.Menu!.NextSync!.Value);
        Assert.True((await wait).Version > v);
    }
}

public class PureTests
{
    [Fact]
    public void Injector_adds_css_and_script_once()
    {
        var html = "<html><body><div></div></body></html>";
        var once = WebInjector.Inject(html, true);
        Assert.Contains("/DvdMenus/web/dvdmenus.js", once);
        Assert.Contains("/DvdMenus/web/dvdmenus.css", once);
        Assert.Equal(once, WebInjector.Inject(once, true));
        Assert.Equal(html, WebInjector.Inject(html, false));
    }

    [Fact]
    public void Ticks_conversion_and_sync_points()
    {
        Assert.Equal(10_000_000, StateMapper.ToTicks(90000));
        Assert.Equal(90000, StateMapper.To90k(10_000_000));
        var t = new ManifestTitle(1, 1, 1, "a.mkv", "main", 810000, Array.Empty<ManifestChapter>(),
            new[] { new ManifestCell(1, 1, 0, 270000, 0), new ManifestCell(1, 2, 270000, 270000, 270000), new ManifestCell(1, 3, 540000, 270000, 540000) },
            Array.Empty<ManifestStream>(), Array.Empty<ManifestStream>());
        Assert.Equal(new[] { 30_000_000L, 60_000_000L, 90_000_000L }, StateMapper.SyncPoints(t));
        Assert.Equal(300000, StateMapper.PgcTimeOf(t, 1, 300000));
    }

    [Fact]
    public void Stream_indexes_follow_mkv_order_and_skip_external_subtitles()
    {
        var streams = new List<MediaBrowser.Model.Entities.MediaStream>
        {
            new() { Index = 0, Type = MediaBrowser.Model.Entities.MediaStreamType.Video },
            new() { Index = 1, Type = MediaBrowser.Model.Entities.MediaStreamType.Audio },
            new() { Index = 2, Type = MediaBrowser.Model.Entities.MediaStreamType.Audio },
            new() { Index = 3, Type = MediaBrowser.Model.Entities.MediaStreamType.Subtitle },
            new() { Index = 4, Type = MediaBrowser.Model.Entities.MediaStreamType.Subtitle, IsExternal = true },
        };
        Assert.Equal(2, JellyfinBridge.StreamIndex(streams, MediaBrowser.Model.Entities.MediaStreamType.Audio, 1));
        Assert.Equal(3, JellyfinBridge.StreamIndex(streams, MediaBrowser.Model.Entities.MediaStreamType.Subtitle, 0));
        Assert.Null(JellyfinBridge.StreamIndex(streams, MediaBrowser.Model.Entities.MediaStreamType.Subtitle, 1));
        Assert.Null(JellyfinBridge.StreamIndex(streams, MediaBrowser.Model.Entities.MediaStreamType.Audio, null));
    }

    [Fact]
    public void Sidecar_candidates_for_main_and_extras()
    {
        Assert.Equal("/m/A (1)/A (1).dvdmenu", Discs.SidecarIndex.Candidates("/m/A (1)/A (1).mkv").First());
    }
}
