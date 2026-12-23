// SPDX-License-Identifier: GPL-2.0-or-later
// The one session API used by the web player (jellyfin-web, iOS/Android webviews) and the TV app.
// Every endpoint except the static script needs a Jellyfin session, and only reaches items the user can see.
using System.Net.Mime;
using System.Reflection;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.DvdMenus.Configuration;
using Jellyfin.Plugin.DvdMenus.Discs;
using Jellyfin.Plugin.DvdMenus.Injection;
using Jellyfin.Plugin.DvdMenus.Sessions;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Jellyfin.Plugin.DvdMenus.Api;

public sealed class CreateSessionRequest
{
    public Guid ItemId { get; set; }
    /// <summary>"web" (the server hands the movie to this Jellyfin session) or "tv" (the app plays it itself).</summary>
    public string Client { get; set; } = "web";
    public string? MenuLang { get; set; }
    public string? AudioLang { get; set; }
    public string? SubLang { get; set; }
}

public sealed class InputRequest
{
    /// <summary>up, down, left, right, enter.</summary>
    public string? Key { get; set; }
    public int? Button { get; set; }
    /// <summary>With Button: select only (false) or select and activate (true, the default).</summary>
    public bool Activate { get; set; } = true;
    /// <summary>root, title, audio, sub, chapter, angle, resume.</summary>
    public string? Menu { get; set; }
    public bool StillDone { get; set; }
    /// <summary>Where the menu clip is now (90 kHz), so a key acts on the buttons on screen.</summary>
    public long? ClipTime { get; set; }
}

public sealed class SyncRequest
{
    /// <summary>tick (menu clip reached NextSync), progress, seek, ended, stopped.</summary>
    public string Event { get; set; } = "progress";
    public long? ClipTime { get; set; }
    public Guid? ItemId { get; set; }
    public long? PositionTicks { get; set; }
    public bool Paused { get; set; }
}

public sealed class UserSettingsDto
{
    public bool DefaultToMenu { get; set; }
    public bool SkipWarnings { get; set; }
}

[ApiController]
[Route("DvdMenus")]
public sealed class DvdMenusController : ControllerBase
{
    private const string UserClaim = "Jellyfin-UserId";
    private const string DeviceClaim = "Jellyfin-DeviceId";
    private static readonly object SettingsLock = new();
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly ISessionManager _jfSessions;
    private readonly SidecarIndex _index;
    private readonly SessionRegistry _registry;
    private readonly JellyfinBridge _bridge;
    private readonly ILocalizationManager _localization;

    public DvdMenusController(ILibraryManager library, IUserManager users, ISessionManager jfSessions, SidecarIndex index, SessionRegistry registry,
        JellyfinBridge bridge, ILocalizationManager localization)
    {
        _localization = localization;
        _library = library;
        _users = users;
        _jfSessions = jfSessions;
        _index = index;
        _registry = registry;
        _bridge = bridge;
    }

    private static PluginConfiguration Config => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    private (Guid User, string Device)? Caller()
    {
        var u = User.FindFirst(UserClaim)?.Value;
        var d = User.FindFirst(DeviceClaim)?.Value ?? string.Empty;
        return Guid.TryParse(u, out var g) && g != Guid.Empty ? (g, d) : null;
    }

    /// <summary>An item the caller can see, or null (not found and not visible look the same).</summary>
    private BaseItem? Visible(Guid itemId, Guid userId)
    {
        var user = _users.GetUserById(userId);
        if (user is null) return null;
        // GetItemById<T>(id, user) is Jellyfin's own access check (library folders, parental rating, ...); IsVisible
        // alone only covers ratings and would let a user without access to the library open the menu.
        var item = _library.GetItemById<BaseItem>(itemId, user);
        return item is not null && item.IsVisible(user, false) ? item : null;
    }

    private DvdMenus.Configuration.UserSetting SettingsFor(Guid userId)
    {
        var c = Config;
        return c.Users.FirstOrDefault(u => u.UserId == userId)
               ?? new DvdMenus.Configuration.UserSetting { UserId = userId, DefaultToMenu = c.DefaultToMenu, SkipWarnings = c.SkipWarnings };
    }

    [HttpGet("Items/{itemId}")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<object> Item([FromRoute] Guid itemId)
    {
        if (Caller() is not var (user, _)) return Unauthorized();
        var item = Visible(itemId, user);
        if (item is null) return NotFound();
        var disc = Config.Enabled ? _index.ForVideo(item.Path) : null;
        var hasMenu = disc is not null && disc.Title is not null && _registry.Available;
        var s = SettingsFor(user);
        return new { HasMenu = hasMenu, s.DefaultToMenu, s.SkipWarnings, Kind = disc?.Title?.Kind };
    }

    [HttpPost("Sessions")]
    [Authorize]
    [Consumes(MediaTypeNames.Application.Json)]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult<StateDto>> Create([FromBody] CreateSessionRequest req)
    {
        if (Caller() is not var (user, device)) return Unauthorized();
        if (!Config.Enabled) return NotFound();
        var item = Visible(req.ItemId, user);
        var disc = item is null ? null : _index.ForVideo(item.Path);
        if (item is null || disc is null) return NotFound();
        if (req.Client is not ("web" or "tv")) return BadRequest();
        string? jf = null;
        if (req.Client == "web")
            jf = _jfSessions.Sessions.Where(x => x.UserId == user && x.DeviceId == device && x.IsActive).OrderByDescending(x => x.LastActivityDate)
                .Select(x => x.Id).FirstOrDefault();
        var settings = SettingsFor(user);
        // tracks: what the client asks for, else the user's own Jellyfin preference, else the menu's language
        var prefs = _users.GetUserById(user);
        var menuLang = Lang(req.MenuLang);
        var opts = new SessionOptions(menuLang, Lang(req.AudioLang) ?? TwoLetter(prefs?.AudioLanguagePreference) ?? menuLang,
            Lang(req.SubLang) ?? TwoLetter(prefs?.SubtitleLanguagePreference) ?? menuLang, settings.SkipWarnings, req.Client);
        // the menu of the disc this file belongs to, keyed to the main movie's item so assets are always reachable
        var main = disc.Manifest.Titles.FirstOrDefault(t => t.Kind == "main");
        var mainItem = main is null ? item : _library.FindByPath(Path.Combine(disc.Folder, main.File), false) ?? item;
        try
        {
            var s = await _registry.CreateAsync(user, device, Visible(mainItem.Id, user)?.Id ?? item.Id, disc, opts, _bridge, jf).ConfigureAwait(false);
            return s.Current;
        }
        catch (SessionLimitException e)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { Error = e.Message });
        }
    }

    private static string? Lang(string? l) => l is { Length: 2 } && l.All(char.IsAsciiLetterLower) ? l : null;

    /// <summary>Jellyfin stores language preferences as three letters ("eng"); discs use two ("en").</summary>
    private string? TwoLetter(string? l) => string.IsNullOrEmpty(l) ? null : Lang(l) ?? Lang(_localization.FindLanguageInfo(l)?.TwoLetterISOLanguageName);

    private DiscSession? Session(string id) => Caller() is var (u, d) ? _registry.Get(id, u, d) : null;

    [HttpGet("Sessions/{id}")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult<StateDto>> State([FromRoute] string id, [FromQuery] long since = -1, [FromQuery] int wait = 0)
    {
        var s = Session(id);
        if (s is null) return NotFound();
        s.Touch();
        try
        {
            return await s.WaitAsync(since, TimeSpan.FromSeconds(Math.Clamp(wait, 0, 25)), HttpContext.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            return new EmptyResult(); // the client went away mid long-poll (menu closed, page left): not an error
        }
    }

    [HttpPost("Sessions/{id}/Input")]
    [Authorize]
    [Consumes(MediaTypeNames.Application.Json)]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult<StateDto>> Input([FromRoute] string id, [FromBody] InputRequest req)
    {
        var s = Session(id);
        if (s is null) return NotFound();
        if (req.Key is { } k)
            return k is "up" or "down" or "left" or "right" or "enter" ? await s.KeyAsync(k, req.ClipTime).ConfigureAwait(false) : BadRequest();
        if (req.Button is int b) return await s.ButtonAsync(b, req.Activate, req.ClipTime).ConfigureAwait(false);
        if (req.Menu is { } m) return await s.MenuAsync(m).ConfigureAwait(false);
        if (req.StillDone) return await s.StillDoneAsync().ConfigureAwait(false);
        return BadRequest();
    }

    [HttpPost("Sessions/{id}/Sync")]
    [Authorize]
    [Consumes(MediaTypeNames.Application.Json)]
    [Produces(MediaTypeNames.Application.Json)]
    public async Task<ActionResult<StateDto>> Sync([FromRoute] string id, [FromBody] SyncRequest req)
    {
        var s = Session(id);
        if (s is null) return NotFound();
        switch (req.Event)
        {
            case "tick" when req.ClipTime is long t:
                return await s.MenuTickAsync(t).ConfigureAwait(false);
            case "progress" or "seek" when req.ItemId is Guid i && req.PositionTicks is long p:
                return await s.ProgressAsync(i, p, req.Paused, req.Event == "seek").ConfigureAwait(false);
            case "ended" when req.ItemId is Guid i:
                return await s.EndedAsync(i).ConfigureAwait(false);
            case "stopped" when req.ItemId is Guid i && req.PositionTicks is long p:
                return await s.StoppedAsync(i, p).ConfigureAwait(false);
            case "menu" when req.ItemId is Guid i && req.PositionTicks is long p:
            {
                // Menu pressed during the movie: disc menu with a resume point, then stop the client's player
                var wasPlaying = s.Current.Mode == "play";
                var st = await s.StoppedAsync(i, p).ConfigureAwait(false);
                if (wasPlaying && s.Options.Client != "tv") await _bridge.StopAsync(s).ConfigureAwait(false);
                return st;
            }
            default:
                return BadRequest();
        }
    }

    [HttpDelete("Sessions/{id}")]
    [Authorize]
    public async Task<ActionResult> Delete([FromRoute] string id)
    {
        var s = Session(id);
        if (s is null) return NotFound();
        await _registry.RemoveAsync(s).ConfigureAwait(false);
        return NoContent();
    }

    /// <summary>A menu clip or highlight image: only entries the manifest lists, with HTTP ranges.</summary>
    [HttpGet("Assets/{itemId}/{**entry}")]
    [Authorize]
    public ActionResult Asset([FromRoute] Guid itemId, [FromRoute] string entry)
    {
        if (Caller() is not var (user, _)) return Unauthorized();
        var item = Visible(itemId, user);
        var disc = item is null ? null : _index.ForVideo(item.Path);
        if (disc is null) return NotFound();
        if (!disc.Assets.Contains(entry)) return NotFound();
        var archive = _index.Archive(disc);
        var stream = archive is null ? null : AssetStream.Open(archive, entry);
        if (stream is null) return NotFound();
        var sha = archive!.Get(entry)!.Sha256;
        var type = entry.EndsWith(".mp4", StringComparison.Ordinal) ? "video/mp4"
            : entry.EndsWith(".mpg", StringComparison.Ordinal) ? "video/mpeg" : "image/png";
        Response.Headers.CacheControl = "private, max-age=86400";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(stream, type, null, new EntityTagHeaderValue("\"" + sha + "\""), enableRangeProcessing: true);
    }

    [HttpGet("UserSettings")]
    [Authorize]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<UserSettingsDto> GetSettings()
    {
        if (Caller() is not var (user, _)) return Unauthorized();
        var s = SettingsFor(user);
        return new UserSettingsDto { DefaultToMenu = s.DefaultToMenu, SkipWarnings = s.SkipWarnings };
    }

    [HttpPost("UserSettings")]
    [Authorize]
    [Consumes(MediaTypeNames.Application.Json)]
    public ActionResult SetSettings([FromBody] UserSettingsDto dto)
    {
        if (Caller() is not var (user, _) || Plugin.Instance is null) return Unauthorized();
        lock (SettingsLock)
        {
            var c = Plugin.Instance.Configuration;
            // a new list: other requests may be reading the old one right now
            c.Users = c.Users.Where(u => u.UserId != user)
                .Append(new DvdMenus.Configuration.UserSetting { UserId = user, DefaultToMenu = dto.DefaultToMenu, SkipWarnings = dto.SkipWarnings }).ToList();
            Plugin.Instance.SaveConfiguration();
        }
        return NoContent();
    }

    /// <summary>Admin: discs found in the libraries, problems, helper and injection status, sessions.</summary>
    [HttpGet("Discs")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces(MediaTypeNames.Application.Json)]
    public ActionResult<object> Discs()
    {
        var items = _library.GetItemList(new InternalItemsQuery { IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Video }, Recursive = true });
        var discs = new List<object>();
        foreach (var i in items)
        {
            if (string.IsNullOrEmpty(i.Path)) continue;
            var sc = Path.ChangeExtension(i.Path, ".dvdmenu");
            if (!System.IO.File.Exists(sc)) continue;
            var d = _index.Load(sc);
            discs.Add(new
            {
                ItemId = i.Id.ToString("N"), i.Name, Sidecar = Path.GetFileName(sc), Ok = d is not null, Error = d is null ? _index.LastError(sc) : null,
                Titles = d?.Manifest.Titles.Count ?? 0, Menus = d?.Manifest.Clips.Count ?? 0, d?.Manifest.Standard,
                MissingTitles = d?.Manifest.Titles.Where(t => !System.IO.File.Exists(Path.Combine(d.Folder, t.File))).Select(t => t.File).ToList(),
            });
            if (discs.Count >= 2000) break;
        }
        return new
        {
            Helper = _registry.HelperStatus,
            Sandbox = _registry.Sandbox,
            WebInjection = WebInjector.Status,
            Sessions = _registry.All.Select(s => new { s.Id, s.Current.Mode, s.Options.Client, s.LastActive }),
            Discs = discs,
            Version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(),
        };
    }

    [HttpGet("web/dvdmenus.js")]
    [AllowAnonymous]
    public ActionResult Script() => Static("dvdmenus.js", "application/javascript");

    [HttpGet("web/dvdmenus.css")]
    [AllowAnonymous]
    public ActionResult Css() => Static("dvdmenus.css", "text/css");

    private ActionResult Static(string name, string type)
    {
        if (!Config.Enabled) return Content("/* DVD Menus is off */", type);
        var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(typeof(Plugin).Namespace + ".Web." + name);
        if (s is null) return NotFound();
        Response.Headers.CacheControl = "no-cache";
        return File(s, type);
    }
}
