// PROTOTYPE phase 0
using System.Net;
using System.Net.Http;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Jellyfin.Plugin.Odysee.Playback;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Odysee;

/// <summary>
/// Enregistre les services du plugin (appelé par PluginManager.RegisterServices, constructeur sans paramètre requis).
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        System.ArgumentNullException.ThrowIfNull(serviceCollection);

        serviceCollection.AddMemoryCache();
        serviceCollection.AddSingleton<OdyseeRequestThrottle>();
        serviceCollection.AddTransient<OdyseeThrottleHandler>();

        serviceCollection.AddHttpClient(OdyseeConstants.HttpClientName, ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 3,
                AutomaticDecompression = DecompressionMethods.All,
            })
            .AddHttpMessageHandler<OdyseeThrottleHandler>();

        serviceCollection.AddHttpClient(OdyseeConstants.HttpClientNoRedirectName, ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
            })
            .AddHttpMessageHandler<OdyseeThrottleHandler>();

        serviceCollection.AddSingleton<IOdyseeSettings, PluginOdyseeSettings>();
        serviceCollection.AddSingleton<IOdyseeClient, OdyseeClient>();
        serviceCollection.AddSingleton<IOdyseeStreamResolver, OdyseeStreamResolver>();
        serviceCollection.AddSingleton<PlayTokenService>();
        serviceCollection.AddSingleton<PlayPathBuilder>();
        serviceCollection.AddSingleton<OdyseeItemLookup>();

        // IChannel n'est pas découvert par GetExports : ChannelManager reçoit IEnumerable<IChannel> (ChannelManager.cs L81).
        serviceCollection.AddSingleton<IChannel, OdyseeChannel>();

        // Garde-fous transcodage + réécriture PlaybackInfo (voir OdyseeTranscodeGuardFilter pour le choix MVC).
        serviceCollection.Configure<MvcOptions>(options =>
        {
            options.Filters.Add<OdyseeTranscodeGuardFilter>();
            options.Filters.Add<OdyseePlaybackInfoFilter>();
        });
    }

    private static void ConfigureClient(HttpClient client)
    {
        client.Timeout = OdyseeConstants.RequestTimeout;
        client.DefaultRequestHeaders.UserAgent.ParseAdd(OdyseeConstants.UserAgent);
    }
}
