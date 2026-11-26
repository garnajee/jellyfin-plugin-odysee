using System;
using System.Net;
using System.Net.Http;
using Jellyfin.Data.Events.Users;
using Jellyfin.Plugin.Odysee.Admin;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Images;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Http;
using Jellyfin.Plugin.Odysee.Playback;
using Jellyfin.Plugin.Odysee.Search;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee;

/// <summary>
/// Registers the plugin services (ADR-001 §3). Called by <c>PluginManager.RegisterServices</c>; constructor
/// without required parameters (<c>IPluginServiceRegistrator.cs</c> L11-18, v12.4).
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        ArgumentNullException.ThrowIfNull(serviceCollection);

        // Clock: TryAdd to never replace a host registration.
        serviceCollection.TryAddSingleton(TimeProvider.System);

        // No services.AddMemoryCache(): the host already registers IMemoryCache (ApplicationHost.cs L503, v12.4);
        // the catalog uses the plugin's own bounded cache (BoundedMemoryCache, audit F11, ADR-005 §4).

        // Configuration, secrets, identity, diagnostics.
        serviceCollection.AddSingleton<IPluginConfigurationAccessor, PluginConfigurationAccessor>();
        serviceCollection.AddSingleton<IOdyseeSettings, PluginOdyseeSettings>();
        serviceCollection.AddSingleton<IPluginKeyStore, PluginKeyStore>();

        // Private channels (ADR-002 §9): persistent slots, slot <-> channel <-> Id mapping.
        serviceCollection.AddSingleton<DisabledUsers>();
        serviceCollection.AddSingleton<UserSlotStore>();
        serviceCollection.AddSingleton<IPrivateChannelStatus>(provider => provider.GetRequiredService<UserSlotStore>());
        serviceCollection.AddSingleton<PrivateChannelDirectory>();
        serviceCollection.AddSingleton<SlotAssignment>();
        serviceCollection.AddSingleton<IOdyseeItemCensus, LibraryItemCensus>();
        serviceCollection.AddSingleton<ItemIdentityProvider>();
        serviceCollection.AddSingleton<IItemIdentityProvider>(provider => provider.GetRequiredService<ItemIdentityProvider>());
        serviceCollection.AddSingleton<IItemIdentityVerifier>(provider => provider.GetRequiredService<ItemIdentityProvider>());
        serviceCollection.AddSingleton<IIdentityKeyAdministration>(provider => provider.GetRequiredService<ItemIdentityProvider>());
        serviceCollection.AddSingleton<PluginMetrics>();
        serviceCollection.AddSingleton<RecentErrors>();

        // Outgoing HTTP clients: no redirect followed (ADR-001 §4), identifiable User-Agent.
        serviceCollection.AddSingleton<OdyseeRequestThrottle>();
        serviceCollection.AddTransient<OdyseeThrottleHandler>();
        serviceCollection.AddHttpClient(OdyseeConstants.HttpClientName, ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(CreateNoRedirectHandler)
            .AddHttpMessageHandler<OdyseeThrottleHandler>();
        serviceCollection.AddHttpClient(OdyseeConstants.HttpClientNoRedirectName, ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(CreateNoRedirectHandler)
            .AddHttpMessageHandler<OdyseeThrottleHandler>();

        // Replaceable Odysee clients, one interface per capability (ADR-001 §2).
        serviceCollection.AddSingleton<IOdyseeCatalogApi, SdkProxyClient>();
        serviceCollection.AddSingleton<LighthouseClient>();
        serviceCollection.AddSingleton<IOdyseeTextSearchApi>(provider => provider.GetRequiredService<LighthouseClient>());
        serviceCollection.AddSingleton<IOdyseeChannelSearchApi>(provider => provider.GetRequiredService<LighthouseClient>());
        serviceCollection.AddSingleton<IOdyseeStreamLocator, RssStreamLocator>();

        serviceCollection.AddSingleton<FolderCatalog>();
        serviceCollection.AddSingleton<OdyseeItemLookup>();

        // Playback (batch L7, ADR-003): dynamic source, native relay to the loopback endpoint, shared budget.
        serviceCollection.AddSingleton(provider =>
        {
            var options = new RateLimiterOptions();
            RuntimeSettingsService.ApplyTo(provider.GetRequiredService<IPluginConfigurationAccessor>().Current, options);
            return new RateLimiter(options, provider.GetRequiredService<TimeProvider>());
        });
        serviceCollection.AddSingleton(provider => new RelayMarker(provider.GetRequiredService<TimeProvider>()));
        serviceCollection.AddSingleton(provider => new RelayTicketStore(provider.GetRequiredService<TimeProvider>()));
        serviceCollection.AddSingleton<RelayAddress>();
        serviceCollection.AddSingleton<PlaybackGate>();
        serviceCollection.AddSingleton(_ => new RedirectTargetValidator(
            (host, ct) => SafeConnector.SystemResolver(host, ct),
            OdyseeUrls.AllowedRedirectHosts));
#pragma warning disable CA2000 // The handler belongs to the client (disposeHandler: true), itself a singleton.
        serviceCollection.AddSingleton(_ => new ProbeHttpClient(SafeImageFetcher.CreateHandler(SafeConnector.SystemResolver, SafeConnector.SystemConnector)));
#pragma warning restore CA2000
        serviceCollection.AddSingleton<CodecStore>();
        serviceCollection.AddSingleton<SignedUrlResolver>();
        serviceCollection.AddSingleton<DynamicSourceFactory>();
        serviceCollection.AddHostedService<SourceModelMigrationService>();
        serviceCollection.AddSingleton<IStoredItemHost, LibraryStoredItemHost>();
        serviceCollection.AddSingleton<StoredItemMaintenance>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<StoredItemMaintenance>());

        // Listing of the private channel folders (IChannelManager resolved on demand).
        serviceCollection.AddSingleton<PrivateChannelLister>();

        // Retention (ADR-002 §3, §9): per-slot registries, host, folder content and background service.
        serviceCollection.AddSingleton<RetentionRegistries>();
        serviceCollection.AddSingleton<IRetentionHost, RetentionHost>();
        serviceCollection.AddSingleton<RetentionCatalog>();
        serviceCollection.AddSingleton<HistoryResyncSignal>();
        serviceCollection.AddHostedService<RetentionService>();

        // Channels, favorites and Subscriptions (v0.2.0 step B, ADR-002 §10): per-slot registry, Jellyfin heart read by
        // IUserDataManager (no parallel favorites system), heart tracking to re-read "Subscriptions". Channel playlists of
        // the channel-only searches (v0.4.1; host resolved on demand, it uses IPlaylistManager).
        serviceCollection.AddSingleton<ChannelRegistries>();
        serviceCollection.AddSingleton<ChannelCatalog>();
        serviceCollection.AddSingleton<ChannelPlaylists>();
        serviceCollection.AddSingleton<IChannelPlaylistHost, ChannelPlaylistHost>();
        serviceCollection.AddSingleton<IChannelThumbnailSource, ChannelThumbnailSource>(); // v0.4.2: channel playlist thumbnail
        serviceCollection.AddSingleton<IChannelPlaylistImages, ChannelPlaylistImages>();
        serviceCollection.AddSingleton<IChannelFavoritesHost, ChannelFavoritesHost>();
        serviceCollection.AddSingleton<CreatorFolders>();
        serviceCollection.AddHostedService<CreatorFavoritesWatcher>();

        // History (private playlist per user) and private channel maintenance (v0.1.0 migration, display name,
        // release and purge of the slots of deleted users).
        serviceCollection.AddSingleton<IHistoryHost, HistoryHost>();
        serviceCollection.AddHostedService<HistoryPlaylistService>();
        serviceCollection.AddSingleton<IPrivateChannelMaintenanceHost, PrivateChannelMaintenanceHost>();
        serviceCollection.AddSingleton<PrivateChannelMaintenance>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<PrivateChannelMaintenance>());
        serviceCollection.AddTransient<IEventConsumer<UserDeletedEventArgs>, UserDeletedConsumer>();

        // Search (ADR-002 §7, §8): all the state is in these singletons; the provider itself, discovered by
        // GetExports, is not registered. None depends on IChannelManager (resolved on demand by SearchHost).
        serviceCollection.AddSingleton<SearchFolderStore>();
        serviceCollection.AddSingleton<ISearchClaimSource>(provider => provider.GetRequiredService<SearchFolderStore>());
        serviceCollection.AddSingleton<ISearchHost, SearchHost>();
        serviceCollection.AddHttpContextAccessor(); // idempotent (TryAdd): the host already registers it (Startup.cs L67)
        serviceCollection.AddSingleton<ISearchPrincipalAccessor, SearchPrincipalAccessor>();
        serviceCollection.AddSingleton<SearchMaterializer>();
        serviceCollection.AddHostedService<SearchPurgeService>();

        // Batch L6: bounded caches and anti-SSRF image fetcher (ADR-005). The disk cache size
        // (50 to 500 MB) comes from the configuration (batch L8) and is applied live (RuntimeSettingsService).
        serviceCollection.AddSingleton(provider => new BoundedMemoryCache(BoundedMemoryCache.DefaultMaxBytes, provider.GetRequiredService<TimeProvider>()));
        serviceCollection.AddSingleton<ThumbnailUrlCache>();
        serviceCollection.AddSingleton(provider => new DiskCache(
            provider.GetRequiredService<IApplicationPaths>(),
            new DiskCacheOptions { MaxMegabytes = provider.GetRequiredService<IPluginConfigurationAccessor>().Current.DiskCacheMaxMegabytes },
            provider.GetRequiredService<ILogger<DiskCache>>(),
            provider.GetRequiredService<TimeProvider>()));
        serviceCollection.AddSingleton<SafeImageFetcher>();
        serviceCollection.AddSingleton<IOdyseeThumbnailUrlBuilder, OdyseeThumbnailUrlBuilder>();

        // Disk cache sweep every 5 min; resolving it at startup instantiates the cache (purge of .tmp files).
        serviceCollection.AddHostedService<CacheMaintenanceService>();

        // Administration settings applied live (rate budget, relays, disk cache size; ADR-006 §2).
        serviceCollection.AddHostedService<RuntimeSettingsService>();

        // IChannel is not discovered by GetExports: ChannelManager receives IEnumerable<IChannel> (ChannelManager.cs L81).
        // One private channel per slot, always MaxSlots instances (stable provider names): the configurable
        // capacity only limits new assignments, without a restart. Never remove any: a channel without a
        // provider is deleted by the host's task after the library scan (ChannelPostScanTask L44-60).
        for (var slot = 0; slot < Domain.ItemIdentity.MaxSlots; slot++)
        {
            var index = slot;
            serviceCollection.AddSingleton<IChannel>(provider => ActivatorUtilities.CreateInstance<OdyseeChannel>(provider, index));
        }

        // Global MVC filters: private channel isolation (before anything else), guard of the stream routes and of the
        // deny list, PlaybackInfo rewriting, filling of a channel playlist on its first opening (v0.4.1).
        serviceCollection.Configure<MvcOptions>(options =>
        {
            options.Filters.Add<PrivateChannelAccessFilter>(PrivateChannelAccessFilter.FilterOrder);
            options.Filters.Add<StreamGuardFilter>();
            options.Filters.Add<PlaybackInfoFilter>();
            options.Filters.Add<ChannelPlaylistFillFilter>();
        });
    }

    private static SocketsHttpHandler CreateNoRedirectHandler() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
    };

    private static void ConfigureClient(HttpClient client)
    {
        client.Timeout = OdyseeConstants.RequestTimeout;
        client.MaxResponseContentBufferSize = OdyseeConstants.MaxResponseBytes;
        client.DefaultRequestHeaders.UserAgent.ParseAdd(OdyseeConstants.UserAgent);
    }
}
