// SPDX-License-Identifier: GPL-2.0-or-later
using Jellyfin.Plugin.DvdMenus.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.DvdMenus;

/// <summary>DVD Menus. Unofficial, not affiliated with the Jellyfin project.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public static readonly Guid PluginId = Guid.Parse("5b8f0d7e-2a41-4c39-9d0e-7c1f3e6a9b24");

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "DVD Menus";

    public override Guid Id => PluginId;

    public override string Description =>
        "Plays ripped DVDs with their original disc menus (made by dvd-packager). Unofficial, not affiliated with the Jellyfin project.";

    public IEnumerable<PluginPageInfo> GetPages() => new[]
    {
        new PluginPageInfo
        {
            Name = "DvdMenus", DisplayName = "DVD Menus", EmbeddedResourcePath = GetType().Namespace + ".Web.configPage.html",
            EnableInMainMenu = true, MenuSection = "server", MenuIcon = "album",
        },
    };
}
