// SPDX-License-Identifier: GPL-2.0-or-later
// Jellyfin's own playback reports (every client sends them) move the disc sessions of web/iOS/Android clients.
// The TV app reports exact positions through the session API instead. Never throws into Jellyfin.
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvdMenus.Sessions;

public sealed class PlaybackSync : IHostedService
{
    private readonly ISessionManager _sessions;
    private readonly SessionRegistry _registry;
    private readonly JellyfinBridge _bridge;
    private readonly ILogger<PlaybackSync> _log;

    public PlaybackSync(ISessionManager sessions, SessionRegistry registry, JellyfinBridge bridge, ILogger<PlaybackSync> log)
    {
        _bridge = bridge;
        _sessions = sessions;
        _registry = registry;
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackProgress += OnProgress;
        _sessions.PlaybackStopped += OnStopped;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessions.PlaybackProgress -= OnProgress;
        _sessions.PlaybackStopped -= OnStopped;
        return Task.CompletedTask;
    }

    private IEnumerable<DiscSession> Matching(PlaybackProgressEventArgs e) =>
        e.Item is null || e.Session is null ? Enumerable.Empty<DiscSession>()
            : _registry.Playing(e.Item.Id, e.Session.Id).Where(s => s.Options.Client != "tv");

    private void OnProgress(object? sender, PlaybackProgressEventArgs e)
    {
        foreach (var s in Matching(e).ToList())
            _ = Safe(() => s.ProgressAsync(e.Item!.Id, e.PlaybackPositionTicks ?? 0, e.IsPaused, false));
    }

    private void OnStopped(object? sender, PlaybackStopEventArgs e)
    {
        if (e.Session is not null) _bridge.PlayerStopped(e.Session.Id);
        foreach (var s in Matching(e).ToList())
        {
            var pos = e.PlaybackPositionTicks ?? 0;
            var end = s.Current.Play?.EndTicks ?? long.MaxValue;
            var ended = e.PlayedToCompletion || pos >= end - TimeSpan.FromSeconds(3).Ticks;
            _ = Safe(() => ended ? s.EndedAsync(e.Item!.Id) : s.StoppedAsync(e.Item!.Id, pos));
        }
    }

    private async Task Safe(Func<Task> f)
    {
        try { await f().ConfigureAwait(false); }
        catch (Exception ex) { _log.LogWarning(ex, "DVD Menus: playback sync failed"); }
    }
}
