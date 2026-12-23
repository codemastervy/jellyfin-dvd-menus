// SPDX-License-Identifier: GPL-2.0-or-later
// One disc menu session: one sandboxed dvdnav-host process, driven only by what the client reports.
// The server never runs a clock of its own for the movie: libdvdnav moves to the client's real MKV position
// (see docs/DESIGN.md §6 for drift handling).
using System.Security.Cryptography;
using DvdMenus.Format.Host;
using DvdMenus.Format.Sidecar;

namespace Jellyfin.Plugin.DvdMenus.Sessions;

public sealed record SessionOptions(string? MenuLang, string? AudioLang, string? SubLang, bool SkipWarnings, string Client);

/// <summary>What the Jellyfin side does when the disc switches between menu and movie.</summary>
public interface IPlaybackBridge
{
    /// <summary>Turns a play target into item id + Jellyfin stream indexes; null when the title's file is not in the library.</summary>
    PlayDto? Resolve(DiscSession s, PlayTarget target);

    /// <summary>Tell the client to play (web/iOS/Android through Jellyfin remote control). Not used for the TV app.</summary>
    Task StartAsync(DiscSession s, PlayDto play);

    /// <summary>Tell the client to stop the movie (the disc left the title by itself, e.g. a PGC ended mid-file).</summary>
    Task StopAsync(DiscSession s);
}

public sealed class DiscSession : IAsyncDisposable
{
    public const string ToEnd = "ADVANCE 999999999999";
    private const long DriftLimit90k = 135000; // 1.5 s
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly IPlaybackBridge _bridge;
    private readonly HostClient _host;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _sawButtons;
    private (int Ttn, long Pos90k)? _resume;

    public DiscSession(Guid userId, string deviceId, Guid itemId, string sidecar, Manifest manifest, HostClient host, SessionOptions opts,
        IPlaybackBridge bridge)
    {
        Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        UserId = userId;
        DeviceId = deviceId;
        ItemId = itemId;
        SidecarPath = sidecar;
        Manifest = manifest;
        _host = host;
        Options = opts;
        _bridge = bridge;
        Current = new StateDto(Id, 0, "starting", null, null, null);
    }

    public string Id { get; }
    public Guid UserId { get; }
    public string DeviceId { get; }
    public Guid ItemId { get; }
    public string SidecarPath { get; }
    public Manifest Manifest { get; }
    public SessionOptions Options { get; }
    public string? JellyfinSessionId { get; set; }
    public DateTime LastActive { get; private set; } = DateTime.UtcNow;
    public StateDto Current { get; private set; }
    public HostState? Host { get; private set; }
    public bool Ended => Current.Mode is "ended" or "error";
    public bool HostAlive => _host.IsAlive;

    // movie position as reported by the client
    public Guid? PlayingItem { get; private set; }
    public long LastPos90k { get; private set; }
    public DateTime LastPosAt { get; private set; }
    public bool Paused { get; private set; }

    public void Touch() => LastActive = DateTime.UtcNow;

    private async Task<HostState> SendAsync(string cmd)
    {
        var r = await _host.SendAsync(cmd).ConfigureAwait(false);
        if (r.Fatal || r.State is null) throw new HostException(r.Error ?? "no state");
        Host = r.State;
        return r.State;
    }

    public async Task StartAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var init = "INIT";
            if (Lang(Options.MenuLang)) init += " menu=" + Options.MenuLang;
            if (Lang(Options.AudioLang)) init += " audio=" + Options.AudioLang;
            if (Lang(Options.SubLang)) init += " sub=" + Options.SubLang;
            await SendAsync(init).ConfigureAwait(false);
            await SendAsync("RUN").ConfigureAwait(false);
            await SettleAsync(fromPlayback: false).ConfigureAwait(false);
        }
        catch (HostException e) { Fail(e.Message); }
        finally { _lock.Release(); }
    }

    private static bool Lang(string? l) => l is { Length: 2 } && char.IsAsciiLetterLower(l[0]) && char.IsAsciiLetterLower(l[1]);

    /// <summary>Runs the VM until it rests somewhere a client can show, then publishes the state.</summary>
    private async Task SettleAsync(bool fromPlayback)
    {
        var wasPlaying = Current.Mode == "play";
        for (var guard = 0; guard < 32; guard++)
        {
            var s = Host!;
            if (s.Phase == "error") { Fail(s.Error ?? "disc error"); return; }
            if (s.Phase == "stop") { Publish("ended", null, null); return; }
            if (s.InTitle)
            {
                var target = StateMapper.Play(Manifest, s);
                var skip = target is null || (Options.SkipWarnings && target.Title.Kind == "warning");
                var play = skip ? null : _bridge.Resolve(this, target!);
                if (play is null)
                {
                    // a title this package left out (filler) or a skipped warning: let the disc run past it
                    await SendAsync(ToEnd).ConfigureAwait(false);
                    continue;
                }
                // libdvdnav resumes at the VOBU at or just before the stop point (VOBUs are <= ~1 s): then use the exact stop
                // position. Anything else (a chapter jump, even close by) is not a resume.
                if (_resume is { } rs && rs.Ttn == target!.Title.Ttn && rs.Pos90k - StateMapper.To90k(play.StartTicks) is >= 0 and <= 108000)
                    play = play with { StartTicks = StateMapper.ToTicks(rs.Pos90k) };
                _resume = null;
                var samePlayback = wasPlaying && fromPlayback && Current.Play?.ItemId == play.ItemId;
                // the movie just goes on: nothing new for clients (no new version, no re-render every progress report)
                if (samePlayback && Current.Play is { } cp && cp.Ttn == play.Ttn &&
                    cp.AudioStreamIndex == play.AudioStreamIndex && cp.SubtitleStreamIndex == play.SubtitleStreamIndex) return;
                Publish("play", null, play);
                if (!samePlayback && Options.Client != "tv")
                {
                    PlayingItem = Guid.Parse(play.ItemId);
                    LastPos90k = StateMapper.To90k(play.StartTicks);
                    LastPosAt = DateTime.UtcNow;
                    Paused = false;
                    await _bridge.StartAsync(this, play).ConfigureAwait(false);
                }
                else if (Options.Client == "tv" && !samePlayback)
                {
                    PlayingItem = Guid.Parse(play.ItemId);
                    LastPos90k = StateMapper.To90k(play.StartTicks);
                    LastPosAt = DateTime.UtcNow;
                }
                return;
            }
            if (s.Buttons is { N: > 0 }) _sawButtons = true;
            if (Options.SkipWarnings && !_sawButtons && s.Buttons is not { N: > 0 } && !(s.Phase == "still" && s.Still == 255))
            {
                // warning screens before the first menu: let them run out at once
                await SendAsync(s.Phase == "still" ? "STILLDONE" : ToEnd).ConfigureAwait(false);
                continue;
            }
            Publish("menu", StateMapper.Menu(Manifest, s, ItemId, Options.MenuLang), null);
            if (wasPlaying && fromPlayback && Options.Client != "tv")
            {
                PlayingItem = null;
                await _bridge.StopAsync(this).ConfigureAwait(false);
            }
            else if (wasPlaying) PlayingItem = null;
            return;
        }
        Fail("the disc did not settle (looping?)");
    }

    private void Publish(string mode, MenuDto? menu, PlayDto? play)
    {
        Current = new StateDto(Id, Current.Version + 1, mode, menu, play, null);
        var old = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.TrySetResult();
    }

    private void Fail(string error)
    {
        _host.Kill();
        Current = new StateDto(Id, Current.Version + 1, "error", null, null, error);
        var old = _changed;
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        old.TrySetResult();
    }

    /// <summary>Waits until the state version passes <paramref name="since"/> or the timeout passes.</summary>
    public async Task<StateDto> WaitAsync(long since, TimeSpan wait, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            // take the signal before looking at the state: a change in between then completes the task already held
            var changed = Volatile.Read(ref _changed);
            if (Current.Version > since || Ended) break;
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) break;
            try { await changed.Task.WaitAsync(left, ct).ConfigureAwait(false); }
            catch (TimeoutException) { break; }
        }
        return Current;
    }

    private async Task<StateDto> Locked(Func<Task> f, bool touch = true)
    {
        if (touch) Touch();
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!Ended) await f().ConfigureAwait(false);
        }
        catch (HostException e) { Fail(e.Message); }
        finally { _lock.Release(); }
        return Current;
    }

    /// <summary>Brings a motion menu up to where the client's clip is, before acting on a key.</summary>
    private async Task CatchUpMenuAsync(long? clipTime)
    {
        if (clipTime is long t && Current.Mode == "menu" && Host is { Phase: not "still" } h && t > h.Time)
            await SendAsync($"ADVANCE {t}").ConfigureAwait(false);
    }

    public Task<StateDto> KeyAsync(string key, long? clipTime) => Locked(async () =>
    {
        if (Current.Mode != "menu") return;
        await CatchUpMenuAsync(clipTime).ConfigureAwait(false);
        await SendAsync("KEY " + key).ConfigureAwait(false);
        await SettleAsync(false).ConfigureAwait(false);
    });

    public Task<StateDto> ButtonAsync(int n, bool activate, long? clipTime) => Locked(async () =>
    {
        if (Current.Mode != "menu" || n is < 1 or > 36) return;
        await CatchUpMenuAsync(clipTime).ConfigureAwait(false);
        await SendAsync((activate ? "ACTIVATE " : "SELECT ") + n).ConfigureAwait(false);
        await SettleAsync(false).ConfigureAwait(false);
    });

    /// <summary>Menu keys: root, title, audio, sub, chapter, angle; "resume" goes back into the movie.</summary>
    public Task<StateDto> MenuAsync(string which) => Locked(async () =>
    {
        var m = which == "resume" ? "escape" : which;
        if (m is not ("root" or "title" or "audio" or "sub" or "chapter" or "angle" or "escape")) return;
        await SendAsync("MENU " + m).ConfigureAwait(false);
        await SettleAsync(false).ConfigureAwait(false);
    });

    public Task<StateDto> StillDoneAsync() => Locked(async () =>
    {
        if (Host?.Phase != "still") return;
        await SendAsync("STILLDONE").ConfigureAwait(false);
        await SettleAsync(false).ConfigureAwait(false);
    });

    /// <summary>A motion menu clip reached <paramref name="clipTime"/> (the NextSync the client was given, or its end).</summary>
    public Task<StateDto> MenuTickAsync(long clipTime) => Locked(async () =>
    {
        if (Current.Mode != "menu" || Host is null || Host.Phase == "still") return;
        await SendAsync($"ADVANCE {Math.Max(clipTime, Host.Time + 1)}").ConfigureAwait(false);
        await SettleAsync(false).ConfigureAwait(false);
    });

    /// <summary>
    /// The client's real movie position. Drift = the report differs from (last report + elapsed) by more than 1.5 s
    /// without a seek: then libdvdnav is re-anchored with a time search, as a hardware player does on a seek.
    /// </summary>
    public Task<StateDto> ProgressAsync(Guid itemId, long positionTicks, bool paused, bool seek) => Locked(async () =>
    {
        if (Current.Mode != "play" || PlayingItem != itemId || Host is null || !Host.InTitle) return;
        var pos = StateMapper.To90k(positionTicks);
        var now = DateTime.UtcNow;
        var predicted = Paused ? LastPos90k : LastPos90k + (long)((now - LastPosAt).TotalSeconds * 90000);
        var drift = Math.Abs(pos - predicted) > DriftLimit90k;
        var backwards = pos + 9000 < LastPos90k;
        LastPos90k = pos;
        LastPosAt = now;
        Paused = paused;
        var title = Current.Play is null ? null : Manifest.Titles.FirstOrDefault(t => t.Ttn == Current.Play.Ttn);
        if (title is null) return;
        var pgcTime = StateMapper.PgcTimeOf(title, Host.Pgcn, pos);
        if (seek || drift || backwards)
            await SendAsync($"SEEK {pgcTime}").ConfigureAwait(false);
        else if (pgcTime > Host.Time)
            await AdvanceInTitleAsync(pgcTime).ConfigureAwait(false);
        else return;
        await SettleAsync(true).ConfigureAwait(false);
    });

    /// <summary>
    /// Runs the title to <paramref name="pgcTime"/>. A still cell inside a title is not in the MKV (the movie just
    /// goes on), so once the movie is past it the still is ended and the disc continues - its cell commands still run.
    /// </summary>
    private async Task AdvanceInTitleAsync(long pgcTime)
    {
        if (Host is { Phase: "still" } && Host.InTitle) await SendAsync("STILLDONE").ConfigureAwait(false);
        for (var guard = 0; guard < 16 && Host is { InTitle: true } h && pgcTime > h.Time; guard++)
        {
            var before = (h.Pgcn, h.Cell, h.Time);
            await SendAsync($"ADVANCE {pgcTime}").ConfigureAwait(false);
            if (Host is { Phase: "still", InTitle: true } st && pgcTime > st.Time)
            {
                await SendAsync("STILLDONE").ConfigureAwait(false);
                continue;
            }
            if (Host is null || (Host.Pgcn, Host.Cell, Host.Time) == before) break;
            if (Host.Phase != "still") break;
        }
    }

    /// <summary>The movie ended (played to the end): the disc continues with the title's post commands.</summary>
    public Task<StateDto> EndedAsync(Guid itemId) => Locked(async () =>
    {
        if (Current.Mode != "play" || PlayingItem != itemId) return;
        PlayingItem = null;
        Publish("menu-pending", null, null);
        await SendAsync(ToEnd).ConfigureAwait(false);
        await SettleAsync(false).ConfigureAwait(false);
    });

    /// <summary>The viewer stopped the movie before its end: like pressing Menu on a player (resume point kept).</summary>
    public Task<StateDto> StoppedAsync(Guid itemId, long positionTicks) => Locked(async () =>
    {
        if (Current.Mode != "play" || PlayingItem != itemId) return;
        var title = Manifest.Titles.FirstOrDefault(t => t.Ttn == Current.Play!.Ttn);
        if (title is not null && Host is not null)
        {
            var pos = StateMapper.To90k(positionTicks);
            await SendAsync($"SEEK {StateMapper.PgcTimeOf(title, Host.Pgcn, pos)}").ConfigureAwait(false);
            _resume = (title.Ttn, pos);
        }
        PlayingItem = null;
        var r = await _host.SendAsync("MENU root").ConfigureAwait(false);
        if (r.R == 1) r = await _host.SendAsync("MENU title").ConfigureAwait(false); // disc without a root menu
        if (r.State is null) throw new HostException(r.Error ?? "menu");
        Host = r.State;
        if (Host.InTitle)
        {
            // no menu at all on this disc: the session ends, the movie stays where it was
            Publish("ended", null, null);
            return;
        }
        Current = Current with { Mode = "menu" }; // not "play" any more, so Settle does not send Stop
        await SettleAsync(false).ConfigureAwait(false);
    });

    /// <summary>Server-side prediction, only for clients that report rarely: run the disc to where the movie must be now.</summary>
    public Task<StateDto> PredictAsync() => Locked(async () =>
    {
        if (Current.Mode != "play" || Paused || PlayingItem is null || Host is null || !Host.InTitle) return;
        var title = Manifest.Titles.FirstOrDefault(t => t.Ttn == Current.Play!.Ttn);
        if (title is null) return;
        var predicted = LastPos90k + (long)((DateTime.UtcNow - LastPosAt).TotalSeconds * 90000);
        if (predicted >= title.Duration - 45000) return; // the end comes as a PlaybackStopped event
        var pgcTime = StateMapper.PgcTimeOf(title, Host.Pgcn, predicted);
        if (pgcTime <= Host.Time) return;
        await AdvanceInTitleAsync(pgcTime).ConfigureAwait(false);
        await SettleAsync(true).ConfigureAwait(false);
    }, touch: false); // the server's own guess is no sign that the viewer is still there

    /// <summary>Next MKV sync point after the last report (90 kHz), for the prediction timer.</summary>
    public long? NextSyncPoint()
    {
        if (Current.Play is null) return null;
        var t = StateMapper.To90k(Current.Play.SyncTicks.FirstOrDefault(x => StateMapper.To90k(x) > LastPos90k + 900, 0));
        return t > 0 ? t : null;
    }

    public async ValueTask DisposeAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _host.DisposeAsync().ConfigureAwait(false);
            if (!Ended) Current = Current with { Mode = "ended", Version = Current.Version + 1 };
            _changed.TrySetResult();
        }
        finally { _lock.Release(); }
    }
}
