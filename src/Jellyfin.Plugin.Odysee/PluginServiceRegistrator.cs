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
/// Enregistre les services du plugin (ADR-001 §3). Appelé par <c>PluginManager.RegisterServices</c> ; constructeur
/// sans paramètre requis (<c>IPluginServiceRegistrator.cs</c> L11-18, v12.4).
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        ArgumentNullException.ThrowIfNull(serviceCollection);

        // Horloge : TryAdd pour ne jamais remplacer un enregistrement de l'hôte.
        serviceCollection.TryAddSingleton(TimeProvider.System);

        // Pas de services.AddMemoryCache() : l'hôte enregistre déjà IMemoryCache (ApplicationHost.cs L503, v12.4) ;
        // le catalogue utilise le cache propre et borné du plugin (BoundedMemoryCache, audit F11, ADR-005 §4).

        // Configuration, secrets, identité, diagnostics.
        serviceCollection.AddSingleton<IPluginConfigurationAccessor, PluginConfigurationAccessor>();
        serviceCollection.AddSingleton<IOdyseeSettings, PluginOdyseeSettings>();
        serviceCollection.AddSingleton<IPluginKeyStore, PluginKeyStore>();

        // Canaux privés (ADR-002 §9) : emplacements persistants, correspondance emplacement ↔ canal ↔ Id.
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

        // Clients HTTP sortants : aucune redirection suivie (ADR-001 §4), User-Agent identifiable.
        serviceCollection.AddSingleton<OdyseeRequestThrottle>();
        serviceCollection.AddTransient<OdyseeThrottleHandler>();
        serviceCollection.AddHttpClient(OdyseeConstants.HttpClientName, ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(CreateNoRedirectHandler)
            .AddHttpMessageHandler<OdyseeThrottleHandler>();
        serviceCollection.AddHttpClient(OdyseeConstants.HttpClientNoRedirectName, ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(CreateNoRedirectHandler)
            .AddHttpMessageHandler<OdyseeThrottleHandler>();

        // Clients Odysee remplaçables, une interface par capacité (ADR-001 §2).
        serviceCollection.AddSingleton<IOdyseeCatalogApi, SdkProxyClient>();
        serviceCollection.AddSingleton<LighthouseClient>();
        serviceCollection.AddSingleton<IOdyseeTextSearchApi>(provider => provider.GetRequiredService<LighthouseClient>());
        serviceCollection.AddSingleton<IOdyseeChannelSearchApi>(provider => provider.GetRequiredService<LighthouseClient>());
        serviceCollection.AddSingleton<IOdyseeStreamLocator, RssStreamLocator>();

        serviceCollection.AddSingleton<FolderCatalog>();
        serviceCollection.AddSingleton<OdyseeItemLookup>();

        // Lecture (lot L7, ADR-003) : source dynamique, relais natif vers le point loopback, budget partagé.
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
#pragma warning disable CA2000 // Le gestionnaire appartient au client (disposeHandler: true), lui-même singleton.
        serviceCollection.AddSingleton(_ => new ProbeHttpClient(SafeImageFetcher.CreateHandler(SafeConnector.SystemResolver, SafeConnector.SystemConnector)));
#pragma warning restore CA2000
        serviceCollection.AddSingleton<CodecStore>();
        serviceCollection.AddSingleton<SignedUrlResolver>();
        serviceCollection.AddSingleton<DynamicSourceFactory>();
        serviceCollection.AddHostedService<SourceModelMigrationService>();
        serviceCollection.AddSingleton<IStoredItemHost, LibraryStoredItemHost>();
        serviceCollection.AddSingleton<StoredItemMaintenance>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<StoredItemMaintenance>());

        // Listage des dossiers des canaux privés (IChannelManager résolu à la demande).
        serviceCollection.AddSingleton<PrivateChannelLister>();

        // Conservation (ADR-002 §3, §9) : registres par emplacement, hôte, contenu du dossier et service de fond.
        serviceCollection.AddSingleton<RetentionRegistries>();
        serviceCollection.AddSingleton<IRetentionHost, RetentionHost>();
        serviceCollection.AddSingleton<RetentionCatalog>();
        serviceCollection.AddHostedService<RetentionService>();

        // Chaînes, favoris et Abonnements (v0.2.0 étape B, ADR-002 §10) : registre par emplacement, cœur Jellyfin lu par
        // IUserDataManager (aucun système de favoris parallèle), suivi des cœurs pour relire « Abonnements ».
        serviceCollection.AddSingleton<ChannelRegistries>();
        serviceCollection.AddSingleton<ChannelCatalog>();
        serviceCollection.AddSingleton<IChannelFavoritesHost, ChannelFavoritesHost>();
        serviceCollection.AddSingleton<CreatorFolders>();
        serviceCollection.AddHostedService<CreatorFavoritesWatcher>();

        // Historique (playlist privée par utilisateur) et maintenance des canaux privés (migration v0.1.0, nom affiché,
        // libération et purge des emplacements des utilisateurs supprimés).
        serviceCollection.AddSingleton<IHistoryHost, HistoryHost>();
        serviceCollection.AddHostedService<HistoryPlaylistService>();
        serviceCollection.AddSingleton<IPrivateChannelMaintenanceHost, PrivateChannelMaintenanceHost>();
        serviceCollection.AddSingleton<PrivateChannelMaintenance>();
        serviceCollection.AddHostedService(provider => provider.GetRequiredService<PrivateChannelMaintenance>());
        serviceCollection.AddTransient<IEventConsumer<UserDeletedEventArgs>, UserDeletedConsumer>();

        // Recherche (ADR-002 §7, §8) : tout l'état est dans ces singletons ; le fournisseur lui-même, découvert par
        // GetExports, n'est pas enregistré. Aucun ne dépend de IChannelManager (résolu à la demande par SearchHost).
        serviceCollection.AddSingleton<SearchFolderStore>();
        serviceCollection.AddSingleton<ISearchClaimSource>(provider => provider.GetRequiredService<SearchFolderStore>());
        serviceCollection.AddSingleton<ISearchHost, SearchHost>();
        serviceCollection.AddHttpContextAccessor(); // idempotent (TryAdd) : l'hôte l'enregistre déjà (Startup.cs L67)
        serviceCollection.AddSingleton<ISearchPrincipalAccessor, SearchPrincipalAccessor>();
        serviceCollection.AddSingleton<SearchMaterializer>();
        serviceCollection.AddHostedService<SearchPurgeService>();

        // Lot L6 : caches bornés et récupérateur d'images anti-SSRF (ADR-005). La taille du cache disque
        // (50 à 500 Mo) vient de la configuration (lot L8) et s'applique à chaud (RuntimeSettingsService).
        serviceCollection.AddSingleton(provider => new BoundedMemoryCache(BoundedMemoryCache.DefaultMaxBytes, provider.GetRequiredService<TimeProvider>()));
        serviceCollection.AddSingleton<ThumbnailUrlCache>();
        serviceCollection.AddSingleton(provider => new DiskCache(
            provider.GetRequiredService<IApplicationPaths>(),
            new DiskCacheOptions { MaxMegabytes = provider.GetRequiredService<IPluginConfigurationAccessor>().Current.DiskCacheMaxMegabytes },
            provider.GetRequiredService<ILogger<DiskCache>>(),
            provider.GetRequiredService<TimeProvider>()));
        serviceCollection.AddSingleton<SafeImageFetcher>();
        serviceCollection.AddSingleton<IOdyseeThumbnailUrlBuilder, OdyseeThumbnailUrlBuilder>();

        // Balayage du cache disque toutes les 5 min ; sa résolution au démarrage instancie le cache (purge des .tmp).
        serviceCollection.AddHostedService<CacheMaintenanceService>();

        // Réglages d'administration appliqués à chaud (budget de débit, relais, taille du cache disque ; ADR-006 §2).
        serviceCollection.AddHostedService<RuntimeSettingsService>();

        // IChannel n'est pas découvert par GetExports : ChannelManager reçoit IEnumerable<IChannel> (ChannelManager.cs L81).
        // Un canal privé par emplacement, toujours MaxSlots instances (noms de fournisseur stables) : la capacité
        // configurable ne limite que les nouvelles affectations, sans redémarrage. Ne jamais en retirer : un canal sans
        // fournisseur est effacé par la tâche de l'hôte après l'analyse de la médiathèque (ChannelPostScanTask L44-60).
        for (var slot = 0; slot < Domain.ItemIdentity.MaxSlots; slot++)
        {
            var index = slot;
            serviceCollection.AddSingleton<IChannel>(provider => ActivatorUtilities.CreateInstance<OdyseeChannel>(provider, index));
        }

        // Filtres MVC globaux : isolation des canaux privés (avant tout), garde des routes de flux et de la liste de
        // refus, réécriture de PlaybackInfo.
        serviceCollection.Configure<MvcOptions>(options =>
        {
            options.Filters.Add<PrivateChannelAccessFilter>(PrivateChannelAccessFilter.FilterOrder);
            options.Filters.Add<StreamGuardFilter>();
            options.Filters.Add<PlaybackInfoFilter>();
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
