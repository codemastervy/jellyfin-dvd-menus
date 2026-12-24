// SPDX-License-Identifier: GPL-2.0-or-later
// All disc menu sessions: limits, lookup bound to user + device, expiry, and the prediction timer.
// A helper crash or a bad disc only ends that session; nothing here throws into Jellyfin.
using System.Collections.Concurrent;
using DvdMenus.Format.Host;
using Jellyfin.Plugin.DvdMenus.Configuration;
using Jellyfin.Plugin.DvdMenus.Discs;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.DvdMenus.Sessions;

public sealed class SessionLimitException : Exception
{
    public SessionLimitException(string message) : base(message) { }
}

public sealed class SessionRegistry : IHostedService, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, DiscSession> _sessions = new(StringComparer.Ordinal);
    private readonly HelperBinary _helper;
    private readonly ILogger<SessionRegistry> _log;
    private readonly object _createLock = new();
    private Timer? _timer;
    private int _ticking;
    private int _starting;

    public SessionRegistry(HelperBinary helper, ILogger<SessionRegistry> log)
    {
        _helper = helper;
        _log = log;
    }

    public bool Sandbox { get; init; } = Environment.GetEnvironmentVariable("DVDMENUS_HOST_NO_SANDBOX") != "1";

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    public IReadOnlyCollection<DiscSession> All => _sessions.Values.ToList();

    public bool Available => _helper.Path is not null;

    public string HelperStatus => _helper.Status;

    public async Task<DiscSession> CreateAsync(Guid userId, string deviceId, Guid itemId, DiscInfo disc, SessionOptions opts, IPlaybackBridge bridge,
        string? jellyfinSessionId)
    {
        var path = _helper.Path ?? throw new SessionLimitException("disc menus are not available on this server: " + _helper.Status);
        var cfg = Config;
        if (cfg.MaxSessions < 1) throw new SessionLimitException("disc menus are limited to 0 on this server");
        List<DiscSession> evict;
        lock (_createLock)
        {
            // one menu per device: a new one replaces the old
            evict = _sessions.Values.Where(s => s.UserId == userId && s.DeviceId == deviceId).ToList();
            var mine = _sessions.Values.Where(s => s.UserId == userId).Except(evict).OrderBy(s => s.LastActive).ToList();
            while (mine.Count >= cfg.MaxSessionsPerUser && mine.Count > 0) { evict.Add(mine[0]); mine.RemoveAt(0); }
            // sessions being started count too, or many requests at once would pass the limit together
            if (_sessions.Count - evict.Count + _starting >= cfg.MaxSessions) throw new SessionLimitException("too many disc menu sessions on this server");
            foreach (var e in evict) _sessions.TryRemove(e.Id, out _);
            _starting++;
        }
        DiscSession s;
        HostClient host;
        try
        {
            foreach (var e in evict) await e.DisposeAsync().ConfigureAwait(false);
            host = HostClient.StartSidecar(new global::DvdMenus.Format.Host.HostOptions { HostPath = path, Sandbox = Sandbox }, disc.SidecarPath);
            s = new DiscSession(userId, deviceId, itemId, disc.SidecarPath, disc.Manifest, host, opts, bridge) { JellyfinSessionId = jellyfinSessionId };
            lock (_createLock)
            {
                _sessions[s.Id] = s; // from "starting" to "open" in one step: counted once
                _starting--;
            }
        }
        catch (Exception e)
        {
            lock (_createLock) _starting--;
            if (e is not HostException) throw;
            _log.LogWarning("DVD Menus: {Error}", e.Message);
            throw new SessionLimitException("the disc menu helper could not be started");
        }
        await s.StartAsync().ConfigureAwait(false);
        if (s.Current.Mode == "error")
            _log.LogWarning("DVD Menus: session for {Sidecar} failed: {Error} {Stderr}", disc.SidecarPath, s.Current.Error, host.StdErr);
        return s;
    }

    /// <summary>A session, only for the user and device that made it.</summary>
    public DiscSession? Get(string id, Guid userId, string deviceId) =>
        _sessions.TryGetValue(id, out var s) && s.UserId == userId && s.DeviceId == deviceId ? s : null;

    public IEnumerable<DiscSession> Playing(Guid itemId, string? jellyfinSessionId) =>
        _sessions.Values.Where(s => s.PlayingItem == itemId && (jellyfinSessionId is null || s.JellyfinSessionId == jellyfinSessionId));

    public async Task RemoveAsync(DiscSession s)
    {
        if (_sessions.TryRemove(s.Id, out _)) await s.DisposeAsync().ConfigureAwait(false);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _timer = new Timer(_ => _ = TickAsync(), null, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(500));
        return Task.CompletedTask;
    }

    private async Task TickAsync()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
        try
        {
            var cfg = Config;
            var now = DateTime.UtcNow;
            foreach (var s in _sessions.Values)
            {
                try
                {
                    var idle = now - s.LastActive;
                    var limit = s.Current.Mode == "play" ? TimeSpan.FromHours(cfg.PlayIdleHours) : TimeSpan.FromMinutes(cfg.MenuIdleMinutes);
                    if (s.Ended && idle > TimeSpan.FromMinutes(2) || idle > limit || (!s.HostAlive && !s.Ended))
                    {
                        await RemoveAsync(s).ConfigureAwait(false);
                        continue;
                    }
                    // prediction: when the movie should have reached the next sync point and the client has not said so
                    if (s.Current.Mode == "play" && !s.Paused && s.Options.Client != "tv" && s.NextSyncPoint() is long sp)
                    {
                        var due = s.LastPosAt + TimeSpan.FromSeconds((sp - s.LastPos90k) / 90000.0);
                        if (now >= due) await s.PredictAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception e)
                {
                    _log.LogWarning(e, "DVD Menus: ending session {Id}", s.Id);
                    await RemoveAsync(s).ConfigureAwait(false);
                }
            }
        }
        finally { Interlocked.Exchange(ref _ticking, 0); }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_timer is not null) await _timer.DisposeAsync().ConfigureAwait(false);
        foreach (var s in _sessions.Values) await RemoveAsync(s).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);
}
