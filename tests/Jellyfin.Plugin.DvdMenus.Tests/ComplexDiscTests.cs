// SPDX-License-Identifier: GPL-2.0-or-later
// The plugin's session code on the "complex" (NTSC, two title sets, 16:9, subtitles, still cell, chained titles,
// GPRM logic, 3-page scenes) and "pal" (two menu languages) test discs from tests/testdiscs/build.py.
using Jellyfin.Plugin.DvdMenus.Sessions;
using Xunit;

namespace Jellyfin.Plugin.DvdMenus.Tests;

public class ComplexDiscTests
{
    private static long Ticks(double seconds) => (long)(seconds * 10_000_000);

    // VMGM grid (2x3): 1 main, 2 scenes, 3 setup, 4 chain, 5 wide, 6 subtitles
    private static async Task<StateDto> HeldGrid(DiscSession s)
    {
        var st = s.Current;
        Assert.Equal("menu", st.Mode);
        Assert.Equal(6, st.Menu!.Buttons.Count);
        return st;
    }

    [Fact]
    public async Task First_play_logo_then_the_grid_menu()
    {
        using var d = TestDisc.Open("complex");
        if (d is null) return;
        var (s, _) = await d.StartAsync();
        await using var _s = s;
        var st = s.Current;
        Assert.Equal("vmgm-0-1-2", st.Menu!.ClipId); // the logo PGC the first-play code jumped to (g0 == 7)
        Assert.Empty(st.Menu.Buttons);
        st = await s.MenuTickAsync(st.Menu.NextSync!.Value);
        Assert.Equal("vmgm-0-1-1", st.Menu!.ClipId);
        Assert.Equal(6, st.Menu.Buttons.Count);
        Assert.Equal(8, s.Host!.Gprm[1]); // the logo's post command: g1 = g0 + 1
    }

    [Fact]
    public async Task Skip_warnings_skips_the_logo()
    {
        using var d = TestDisc.Open("complex");
        if (d is null) return;
        var (s, _) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        Assert.Equal("vmgm-0-1-1", s.Current.Menu!.ClipId);
    }

    [Fact]
    public async Task Grid_navigation_in_four_directions()
    {
        using var d = TestDisc.Open("complex");
        if (d is null) return;
        var (s, _) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        await HeldGrid(s);
        int H(StateDto x) => x.Menu!.Highlighted;
        Assert.Equal(2, H(await s.KeyAsync("right", null)));
        Assert.Equal(5, H(await s.KeyAsync("down", null)));
        Assert.Equal(4, H(await s.KeyAsync("left", null)));
        Assert.Equal(6, H(await s.KeyAsync("left", null))); // wraps within the row
        Assert.Equal(3, H(await s.KeyAsync("up", null)));
        var m = s.Current.Menu!;
        var b2 = m.Buttons.Single(b => b.N == 2);
        Assert.Equal((290, 100), (b2.X0, b2.Y0));
    }

    [Fact]
    public async Task Setup_menu_remembers_a_highlight_and_picks_the_second_audio_track()
    {
        using var d = TestDisc.Open("complex");
        if (d is null) return;
        var (s, b) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        var st = await s.ButtonAsync(3, true, null); // VMGM "setup" -> title set 1 root (g5 = 1)
        Assert.Equal("vtsm-1-1-1", st.Menu!.ClipId);
        Assert.Equal(6, st.Menu.Buttons.Count);
        Assert.Equal(1, s.Host!.Gprm[5]);
        st = await s.ButtonAsync(4, true, null); // root "setup" -> setup menu
        Assert.Equal(3, st.Menu!.Buttons.Count);
        st = await s.ButtonAsync(1, true, null); // "remember": g3 = 1, the root's pre-command now highlights button 4
        Assert.Equal("vtsm-1-1-1", st.Menu!.ClipId);
        Assert.Equal(4, st.Menu.Highlighted);
        st = await s.ButtonAsync(4, true, null);
        st = await s.ButtonAsync(2, true, null); // "audio 2": audio = 1, g3 = 0
        Assert.Equal(1, st.Menu!.Highlighted);
        st = await s.ButtonAsync(1, true, null); // Play
        Assert.Equal("play", st.Mode);
        Assert.Equal(1, st.Play!.AudioStreamIndex);
        Assert.Equal("play 1 @0 audio 1", b.Calls[^1]);
    }

    [Fact]
    public async Task Subtitle_menu_turns_french_on_and_off()
    {
        using var d = TestDisc.Open("complex");
        if (d is null) return;
        var (s, _) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        var st = await s.ButtonAsync(6, true, null); // VMGM "subtitles" -> the title set's subtitle menu
        Assert.Equal(3, st.Menu!.Buttons.Count);
        st = await s.ButtonAsync(3, true, null); // fr
        st = await s.ButtonAsync(1, true, null); // Play
        Assert.Equal(1, st.Play!.SubtitleStreamIndex);
        st = await s.StoppedAsync(FakeBridge.ItemOf(1), Ticks(1));
        Assert.Equal("menu", st.Mode);
        st = await s.MenuAsync("sub");
        Assert.Equal(3, st.Menu!.Buttons.Count);
        st = await s.ButtonAsync(1, true, null); // off
        st = await s.ButtonAsync(1, true, null); // Play
        Assert.Equal(-1, st.Play!.SubtitleStreamIndex);
    }

    [Fact]
    public async Task Chained_titles_play_one_after_the_other_then_the_menu()
    {
        using var d = TestDisc.Open("complex");
        if (d is null) return;
        var (s, b) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        var st = await s.ButtonAsync(4, true, null);
        Assert.Equal(2, st.Play!.Ttn);
        st = await s.EndedAsync(FakeBridge.ItemOf(2));
        Assert.Equal("play", st.Mode);
        Assert.Equal(3, st.Play!.Ttn);
        Assert.Equal(FakeBridge.ItemOf(3).ToString("N"), st.Play.ItemId);
        st = await s.EndedAsync(FakeBridge.ItemOf(3));
        Assert.Equal("menu", st.Mode);
        Assert.Equal("vtsm-1-1-1", st.Menu!.ClipId);
        Assert.Equal(new[] { "play 2 @0 audio 0", "play 3 @0 audio 0" }, b.Calls);
    }

    [Fact]
    public async Task Widescreen_title_set_menu_times_out_into_its_title_then_back_to_the_top_menu()
    {
        using var d = TestDisc.Open("complex");
        if (d is null) return;
        var (s, _) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        var st = await s.ButtonAsync(5, true, null);
        Assert.Equal("vtsm-2-1-1", st.Menu!.ClipId);
        Assert.Equal("16:9", st.Menu.Aspect);
        Assert.Equal(2, st.Menu.Buttons.Count);
        Assert.False(st.Menu.Loop);
        // nobody presses anything: the motion menu runs out and its post command plays the title
        for (var i = 0; i < 8 && st.Mode == "menu"; i++) st = await s.MenuTickAsync(st.Menu!.NextSync ?? st.Menu.CellEnd);
        Assert.Equal("play", st.Mode);
        Assert.Equal(4, st.Play!.Ttn);
        st = await s.EndedAsync(FakeBridge.ItemOf(4));
        Assert.Equal("vmgm-0-1-1", st.Menu!.ClipId);
    }

    [Fact]
    public async Task Main_title_runs_through_its_still_cell_and_cell_command_to_the_menu()
    {
        using var d = TestDisc.Open("complex");
        if (d is null) return;
        var (s, _) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        await s.ButtonAsync(1, true, null);
        var item = FakeBridge.ItemOf(1);
        StateDto st = s.Current;
        var version = st.Version;
        for (var t = 1; t <= 11; t++)
        {
            st = await s.ProgressAsync(item, Ticks(t), false, false);
            Assert.Equal("play", st.Mode);
        }
        Assert.Equal(version, st.Version); // the movie going on is not a new state for clients
        Assert.Equal(1, s.Host!.Gprm[4]); // cell 4's command ran
        st = await s.EndedAsync(item);
        Assert.Equal("menu", st.Mode);
        Assert.Equal("vtsm-1-1-1", st.Menu!.ClipId);
    }

    [Fact]
    public async Task Scene_pages_and_a_chapter_on_page_two()
    {
        using var d = TestDisc.Open("complex");
        if (d is null) return;
        var (s, _) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        var st = await s.ButtonAsync(2, true, null); // VMGM "scenes" -> page 1
        Assert.Equal("vtsm-1-1-2", st.Menu!.ClipId);
        Assert.Equal(5, st.Menu.Buttons.Count);
        Assert.True(st.Menu.Loop);
        st = await s.ButtonAsync(5, true, null); // next -> page 2
        Assert.Equal("vtsm-1-1-3", st.Menu!.ClipId);
        st = await s.ButtonAsync(4, true, null); // prev -> page 1
        Assert.Equal("vtsm-1-1-2", st.Menu!.ClipId);
        st = await s.ButtonAsync(4, true, null); // prev wraps -> page 3
        Assert.Equal("vtsm-1-1-4", st.Menu!.ClipId);
        st = await s.ButtonAsync(5, true, null); // next wraps -> page 1
        st = await s.ButtonAsync(5, true, null); // page 2
        st = await s.ButtonAsync(2, true, null); // chapter 5, authored at 8 s (dvdauthor puts it on the GOP before)
        Assert.Equal("play", st.Mode);
        Assert.Equal(1, st.Play!.Ttn);
        var ch5 = d.Manifest.Titles.Single(t => t.Ttn == 1).Chapters.Single(c => c.Ptt == 5);
        Assert.Equal(StateMapper.ToTicks(ch5.MkvTime), st.Play.StartTicks);
        Assert.InRange(st.Play.StartTicks, Ticks(7.5), Ticks(8.1));
    }

    [Fact]
    public async Task Disc_resume_button_continues_where_the_viewer_stopped()
    {
        using var d = TestDisc.Open("complex");
        if (d is null) return;
        var (s, b) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        await s.ButtonAsync(1, true, null);
        var item = FakeBridge.ItemOf(1);
        await s.ProgressAsync(item, Ticks(2), false, false);
        await s.ProgressAsync(item, Ticks(3), false, false);
        var st = await s.StoppedAsync(item, Ticks(3.2));
        Assert.Equal("vtsm-1-1-1", st.Menu!.ClipId);
        st = await s.ButtonAsync(5, true, null); // the disc's own "Resume" button (a resume command)
        Assert.Equal("play", st.Mode);
        Assert.Equal(Ticks(3.2), st.Play!.StartTicks);
        Assert.Equal("play 1 @3200 audio 0", b.Calls[^1]);
    }

    [Fact]
    public async Task Top_menu_from_the_title_then_scenes()
    {
        using var d = TestDisc.Open("complex");
        if (d is null) return;
        var (s, _) = await d.StartAsync(skipWarnings: true);
        await using var _s = s;
        await s.ButtonAsync(1, true, null);
        await s.ProgressAsync(FakeBridge.ItemOf(1), Ticks(2.5), false, false);
        var st = await s.MenuAsync("title");
        Assert.Equal("vmgm-0-1-1", st.Menu!.ClipId);
        st = await s.ButtonAsync(2, true, null);
        Assert.Equal("vtsm-1-1-2", st.Menu!.ClipId);
    }

    [Theory]
    [InlineData("en", 3, 0)]
    [InlineData("de", 4, 1)]
    [InlineData("fr", 3, 0)] // no French menu: libdvdnav falls back to the first language unit, audio to the lowest stream
    public async Task Pal_disc_menu_language_and_preferred_audio(string lang, int buttons, int audio)
    {
        using var d = TestDisc.Open("pal");
        if (d is null) return;
        var (s, b) = await d.StartAsync(skipWarnings: true, lang: lang);
        await using var _s = s;
        var st = s.Current;
        Assert.Equal("menu", st.Mode);
        Assert.Equal(576, st.Menu!.FrameHeight);
        Assert.Equal(lang == "de" ? "vtsm-1-2-1" : "vtsm-1-1-1", st.Menu.ClipId); // the German unit's own video
        Assert.Equal(buttons, st.Menu.Buttons.Count);
        st = await s.ButtonAsync(1, true, null);
        Assert.Equal("play", st.Mode);
        Assert.Equal(audio, st.Play!.AudioStreamIndex);
        if (lang == "de")
        {
            st = await s.StoppedAsync(FakeBridge.ItemOf(1), Ticks(1));
            st = await s.ButtonAsync(4, true, null); // only on the German menu: chapter 2
            var ch2 = d.Manifest.Titles.Single(t => t.Ttn == 1).Chapters.Single(c => c.Ptt == 2);
            Assert.Equal(StateMapper.ToTicks(ch2.MkvTime), st.Play!.StartTicks);
        }
    }
}
