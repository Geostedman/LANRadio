using Jellyfin.Plugin.LanRadio.Cast;
using Jellyfin.Plugin.LanRadio.Radio;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.LanRadio;

/// <summary>
/// Registers plugin services.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<StationManager>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<StationManager>());
        serviceCollection.AddSingleton<CastManager>();
        serviceCollection.AddSingleton<IStartupFilter, JellyfinPageFilter>();
    }
}
