using System.Reflection;
using DvdMenus.Format.Sidecar;
using Jellyfin.Plugin.DvdMenus.Discs;
using Jellyfin.Plugin.DvdMenus.Injection;
using Jellyfin.Plugin.DvdMenus.Sessions;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.DvdMenus.Tests;

/// <summary>IApplicationPaths with only a cache folder.</summary>
public class PathsStub : DispatchProxy
{
    public string Cache = "";

    public static IApplicationPaths At(string cache)
    {
        var p = Create<IApplicationPaths, PathsStub>();
        ((PathsStub)(object)p).Cache = cache;
        return p;
    }

    protected override object? Invoke(MethodInfo? m, object?[]? args) =>
        m!.Name == "get_CachePath" ? Cache : throw new NotSupportedException(m.Name);
}

public class RobustnessTests
{
    [Fact]
    public async Task Long_poll_never_misses_a_change()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var (s, _) = await d.StartAsync();
        await using var _s = s;
        await s.MenuTickAsync(s.Current.Menu!.NextSync!.Value);
        await s.StillDoneAsync(); // the root menu: down and up change the state at once
        for (var i = 0; i < 150; i++)
        {
            var v = s.Current.Version;
            var waits = Enumerable.Range(0, 4).Select(_ => Task.Run(() => s.WaitAsync(v, TimeSpan.FromSeconds(20), CancellationToken.None))).ToArray();
            await s.KeyAsync(i % 2 == 0 ? "down" : "up", null);
            Assert.True(s.Current.Version > v);
            await Task.WhenAll(waits).WaitAsync(TimeSpan.FromSeconds(5)); // a missed signal would take 20 s
        }
    }

    [Fact]
    public async Task The_servers_own_prediction_does_not_keep_a_session_alive()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        var (s, _) = await d.StartAsync();
        await using var _s = s;
        await s.MenuTickAsync(s.Current.Menu!.NextSync!.Value);
        await s.StillDoneAsync();
        await s.ButtonAsync(1, true, null);
        Assert.Equal("play", s.Current.Mode);
        var seen = s.LastActive;
        await Task.Delay(30);
        await s.PredictAsync();
        Assert.Equal(seen, s.LastActive);
        await s.ProgressAsync(s.PlayingItem!.Value, 10_000_000, false, false); // a report of the player does
        Assert.True(s.LastActive > seen);
    }

    [Fact]
    public async Task Many_requests_at_once_stay_within_the_limits()
    {
        using var d = TestDisc.Open();
        if (d is null) return;
        await using var reg = new SessionRegistry(new HelperBinary(PathsStub.At(d.Dir), NullLogger<HelperBinary>.Instance), NullLogger<SessionRegistry>.Instance)
            { Sandbox = TestDisc.Sandbox };
        var disc = new DiscInfo(d.Sidecar, d.Dir, d.Manifest, null, 0, default, DiscInfo.AssetsOf(d.Manifest));
        var opts = new SessionOptions("en", "en", "en", false, "tv");
        var made = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(async () =>
        {
            try { return await reg.CreateAsync(Guid.NewGuid(), "dev" + i, Guid.NewGuid(), disc, opts, new FakeBridge(), null); }
            catch (SessionLimitException) { return null; }
        })));
        Assert.Equal(8, made.Count(x => x is not null)); // the default limit of the server
        Assert.Equal(8, reg.All.Count);
        // room again after one is closed
        await reg.RemoveAsync(made.First(x => x is not null)!);
        Assert.Equal("menu", (await reg.CreateAsync(Guid.NewGuid(), "late", Guid.NewGuid(), disc, opts, new FakeBridge(), null)).Current.Mode);
    }

    [Fact]
    public void A_sidecar_that_could_not_be_read_is_tried_again()
    {
        var dir = Directory.CreateTempSubdirectory("idx").FullName;
        var sc = Path.Combine(dir, "M.dvdmenu");
        try
        {
            using (var w = SidecarWriter.Create(sc))
                w.Add("manifest.json", new Manifest(1, "t", "ab", "PAL", 720, 576, Array.Empty<string>(), Array.Empty<ManifestTitle>(),
                    Array.Empty<ManifestClip>(), Array.Empty<ManifestOverlay>()).ToJson());
            var index = new SidecarIndex(NullLogger<SidecarIndex>.Instance);
            File.SetUnixFileMode(sc, UnixFileMode.None);
            if (Environment.UserName == "root") return; // root reads it anyway
            Assert.Null(index.Load(sc));
            Assert.NotNull(index.LastError(sc));
            File.SetUnixFileMode(sc, UnixFileMode.UserRead); // neither size nor date changes
            Assert.NotNull(index.Load(sc));
            Assert.Null(index.LastError(sc));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Only_clips_and_highlight_images_are_assets()
    {
        var m = new Manifest(1, "t", "ab", "PAL", 720, 576, Array.Empty<string>(), Array.Empty<ManifestTitle>(),
            new[] { new ManifestClip("c", "vmgm", 0, "en", 1, "clips/h/c.mp4", null, 1, 0, false, Array.Empty<ManifestClipCell>(), "4:3") },
            new[] { new ManifestOverlay("c", 1, 0, "normal", "o/base.png", new[] { new ManifestButton(1, 0, 0, 1, 1, "o/s.png", null) }) });
        Assert.Equal(new[] { "clips/h/c.mp4", "o/base.png", "o/s.png" }, DiscInfo.AssetsOf(m).Order());
    }

    [Fact]
    public void The_script_loads_with_a_base_url()
    {
        var html = WebInjector.Inject("<html><body></body></html>", true);
        foreach (var page in new[] { "http://h/web/", "http://h/web/index.html", "http://h/jellyfin/web/index.html" })
        {
            var src = System.Text.RegularExpressions.Regex.Match(html, "src=\"([^\"]+)\"").Groups[1].Value;
            Assert.Equal(page[..page.IndexOf("/web/", StringComparison.Ordinal)] + "/DvdMenus/web/dvdmenus.js", new Uri(new Uri(page), src).ToString());
        }
    }
}
