// SPDX-License-Identifier: GPL-2.0-or-later
using Jellyfin.Plugin.DvdMenus.Discs;
using Jellyfin.Plugin.DvdMenus.Injection;
using Jellyfin.Plugin.DvdMenus.Sessions;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.DvdMenus;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<SidecarIndex>();
        serviceCollection.AddSingleton<HelperBinary>();
        serviceCollection.AddSingleton<JellyfinBridge>();
        serviceCollection.AddSingleton<SessionRegistry>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<SessionRegistry>());
        serviceCollection.AddHostedService<PlaybackSync>();
        serviceCollection.AddHostedService<WebInjector>();
    }
}
