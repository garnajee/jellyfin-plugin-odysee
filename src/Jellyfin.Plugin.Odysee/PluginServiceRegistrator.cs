// PROTOTYPE phase 0
using System.Net;
using System.Net.Http;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Filters;
using Jellyfin.Plugin.Odysee.Odysee;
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

        // L0 (phase 3) experiment services.
        serviceCollection.AddSingleton<L0.L0Runtime>();
        serviceCollection.AddSingleton<L0.L0RelayAddress>();
        serviceCollection.AddSingleton<L0.L0RetentionRegistry>();
        serviceCollection.AddSingleton<L0.L0RetentionService>();
        serviceCollection.AddHttpContextAccessor();
        serviceCollection.AddHostedService<L0.L0HostedService>(); // L0.7

        // IChannel n'est pas découvert par GetExports : ChannelManager reçoit IEnumerable<IChannel> (ChannelManager.cs L81).
        serviceCollection.AddSingleton<IChannel, OdyseeChannel>();

        // L0: stream guard (ADR-003 §3a/§6) + PlaybackInfo flags (ADR-003 §1). Prototype filters no longer registered.
        serviceCollection.Configure<MvcOptions>(options =>
        {
            options.Filters.Add<L0.L0StreamGuardFilter>();
            options.Filters.Add<L0.L0PlaybackInfoFilter>();
        });
    }

    private static void ConfigureClient(HttpClient client)
    {
        client.Timeout = OdyseeConstants.RequestTimeout;
        client.DefaultRequestHeaders.UserAgent.ParseAdd(OdyseeConstants.UserAgent);
    }
}
