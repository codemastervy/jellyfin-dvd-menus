// SPDX-License-Identifier: GPL-2.0-or-later
// Disc session <-> Jellyfin: title file -> library item (only if the user can see it), DVD tracks -> MediaStream
// indexes, and the remote-control Play/Stop commands that hand the movie to the client's own player.
using System.Collections.Concurrent;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvdMenus.Sessions;

public sealed class JellyfinBridge : IPlaybackBridge
{
    private readonly ILibraryManager _library;
    private readonly IMediaSourceManager _sources;
    private readonly ISessionManager _sessions;
    private readonly IUserManager _users;
    private readonly ILogger<JellyfinBridge> _log;

    // Stop commands sent to a player that hasn't confirmed them yet. A Play sent while the player is still closing the
    // last movie gets lost (jellyfin-web drops it), e.g. Menu then Extras straight away: Play waits for the stop first.
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _stopping = new();
    internal static TimeSpan StopWait { get; set; } = TimeSpan.FromSeconds(3);

    public JellyfinBridge(ILibraryManager library, IMediaSourceManager sources, ISessionManager sessions, IUserManager users, ILogger<JellyfinBridge> log)
    {
        _library = library;
        _sources = sources;
        _sessions = sessions;
        _users = users;
        _log = log;
    }

    /// <summary>The library item of a title file next to the sidecar, if the user may see it.</summary>
    public BaseItem? ItemFor(DiscSession s, string relativeFile)
    {
        var folder = Path.GetDirectoryName(s.SidecarPath)!;
        var full = Path.GetFullPath(Path.Combine(folder, relativeFile));
        if (!full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
        var item = _library.FindByPath(full, false);
        var user = _users.GetUserById(s.UserId);
        if (item is null || user is null) return null;
        // Jellyfin's own access check (library folders included), not just ratings
        return _library.GetItemById<BaseItem>(item.Id, user) is not null && item.IsVisible(user, false) ? item : null;
    }

    public static int? StreamIndex(IReadOnlyList<MediaStream> streams, MediaStreamType type, int? order)
    {
        if (order is not int o) return null;
        var list = streams.Where(x => x.Type == type && !x.IsExternal).OrderBy(x => x.Index).ToList();
        return o >= 0 && o < list.Count ? list[o].Index : null;
    }

    public PlayDto? Resolve(DiscSession s, PlayTarget target)
    {
        var item = ItemFor(s, target.Title.File);
        if (item is null)
        {
            _log.LogInformation("DVD Menus: title {Ttn} ({File}) is not in the library", target.Title.Ttn, target.Title.File);
            return null;
        }
        var streams = _sources.GetMediaStreams(item.Id);
        var audio = StreamIndex(streams, MediaStreamType.Audio, target.AudioOrder);
        // -1 = subtitles off (Jellyfin's convention); forced subtitles still show if the client honours the flag
        var sub = StreamIndex(streams, MediaStreamType.Subtitle, target.SubtitleOrder) ?? -1;
        return new PlayDto(item.Id.ToString("N"), item.Id.ToString("N"), StateMapper.ToTicks(target.Mkv90k),
            StateMapper.ToTicks(target.Title.Duration), audio, sub, target.Title.Ttn, StateMapper.SyncPoints(target.Title));
    }

    public async Task StartAsync(DiscSession s, PlayDto play)
    {
        if (s.JellyfinSessionId is null) return;
        var req = new PlayRequest
        {
            ItemIds = new[] { Guid.Parse(play.ItemId) },
            StartPositionTicks = play.StartTicks,
            PlayCommand = PlayCommand.PlayNow,
            ControllingUserId = s.UserId,
            AudioStreamIndex = play.AudioStreamIndex,
            SubtitleStreamIndex = play.SubtitleStreamIndex,
            MediaSourceId = play.MediaSourceId,
        };
        if (_stopping.TryGetValue(s.JellyfinSessionId, out var stopping))
        {
            await Task.WhenAny(stopping.Task, Task.Delay(StopWait)).ConfigureAwait(false);
            _stopping.TryRemove(new KeyValuePair<string, TaskCompletionSource>(s.JellyfinSessionId, stopping));
        }
        try { await _sessions.SendPlayCommand(s.JellyfinSessionId, s.JellyfinSessionId, req, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception e) // remote control must never break the session
        {
            _log.LogWarning("DVD Menus: could not start playback on {Session}: {Error}", s.JellyfinSessionId, e.Message);
        }
    }

    /// <summary>A Jellyfin player reported a stop (any item): a Play waiting for it may go now.</summary>
    public void PlayerStopped(string jellyfinSessionId)
    {
        if (_stopping.TryRemove(jellyfinSessionId, out var t)) t.TrySetResult();
    }

    public async Task StopAsync(DiscSession s)
    {
        if (s.JellyfinSessionId is null) return;
        var req = new PlaystateRequest { Command = PlaystateCommand.Stop, ControllingUserId = s.UserId.ToString("N") };
        // only a player that is playing something will confirm the stop
        if (_sessions.Sessions.Any(x => x.Id == s.JellyfinSessionId && x.NowPlayingItem is not null))
            _stopping[s.JellyfinSessionId] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try { await _sessions.SendPlaystateCommand(s.JellyfinSessionId, s.JellyfinSessionId, req, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception e) // remote control must never break the session
        {
            _log.LogWarning("DVD Menus: could not stop playback on {Session}: {Error}", s.JellyfinSessionId, e.Message);
        }
    }
}
