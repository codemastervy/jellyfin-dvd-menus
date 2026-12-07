// SPDX-License-Identifier: GPL-2.0-or-later
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.DvdMenus.Configuration;

public class UserSetting
{
    public Guid UserId { get; set; }
    /// <summary>Play opens the disc menu instead of the movie, for discs that have one.</summary>
    public bool DefaultToMenu { get; set; }
    /// <summary>Skip warning screens and trailers that play before the menu (as far as the disc allows).</summary>
    public bool SkipWarnings { get; set; }
}

public class PluginConfiguration : BasePluginConfiguration
{
    public bool Enabled { get; set; } = true;
    /// <summary>Default for users who have not chosen.</summary>
    public bool DefaultToMenu { get; set; }
    public bool SkipWarnings { get; set; }
    public int MaxSessionsPerUser { get; set; } = 2;
    public int MaxSessions { get; set; } = 8;
    public int MenuIdleMinutes { get; set; } = 15;
    public int PlayIdleHours { get; set; } = 6;
#pragma warning disable CA2227 // XML serialisation needs a setter
    public List<UserSetting> Users { get; set; } = new();
#pragma warning restore CA2227
}
