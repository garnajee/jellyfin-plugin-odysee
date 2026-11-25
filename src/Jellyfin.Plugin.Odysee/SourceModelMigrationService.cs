using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee;

/// <summary>
/// Passage du modèle de source statique (prototype) au modèle dynamique (ADR-003 §2, lot L7), une seule fois :
/// pour chaque élément vidéo du canal, <c>Path</c> (ancienne URL de relais à jeton, audit M1) est remis à null en base et
/// <c>channelmediasourceinfos.json</c> est supprimé.
/// </summary>
/// <remarks>
/// Pourquoi : les sources statiques ne sont réécrites par <c>ChannelManager</c> que si l'élément est nouveau ou mis à
/// jour de force (<c>ChannelManager.cs</c> L1171-1183, v12.4) ; un élément conservé ou issu de la recherche peut ne plus
/// jamais être listé. Un <c>Path</c> restant ferait renvoyer une vraie source statique au lieu du <c>Placeholder</c>,
/// d'où des Id de source en double, voire une sonde distante (<c>MediaSourceManager.GetPlaybackMediaSources</c>
/// L176-195). La migration est tentée au démarrage, puis toutes les minutes en cas d'échec (au plus 10 fois).
/// </remarks>
public sealed class SourceModelMigrationService : BackgroundService
{
    /// <summary>Nom du fichier des sources statiques de l'hôte.</summary>
    public const string SavedSourcesFileName = "channelmediasourceinfos.json";

    private readonly ILibraryManager _libraryManager;
    private readonly OdyseeItemLookup _lookup;
    private readonly IPluginConfigurationAccessor _configuration;
    private readonly ILogger<SourceModelMigrationService> _logger;
    private bool _done;

    /// <summary>
    /// Initializes a new instance of the <see cref="SourceModelMigrationService"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="lookup">Id du canal Odysee.</param>
    /// <param name="configuration">Configuration (version du modèle déjà appliquée).</param>
    /// <param name="logger">Journal.</param>
    public SourceModelMigrationService(ILibraryManager libraryManager, OdyseeItemLookup lookup, IPluginConfigurationAccessor configuration, ILogger<SourceModelMigrationService> logger)
    {
        _libraryManager = libraryManager;
        _lookup = lookup;
        _configuration = configuration;
        _logger = logger;
    }

    /// <inheritdoc />
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await TryMigrateAsync(cancellationToken).ConfigureAwait(false);
        await base.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Applique la migration si elle ne l'a pas encore été.
    /// </summary>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Vrai si la migration est faite (maintenant ou avant).</returns>
    internal async Task<bool> TryMigrateAsync(CancellationToken cancellationToken)
    {
        if (_done || _configuration.Current.SourceModelVersion >= PluginConfiguration.CurrentSourceModelVersion)
        {
            _done = true;
            return true;
        }

        try
        {
            var items = _libraryManager.GetItemList(new InternalItemsQuery
            {
                ChannelIds = _lookup.Directory.ChannelIds.Append(_lookup.Directory.LegacyChannelId).ToArray(),
                IncludeItemTypes = new[] { BaseItemKind.Video },
                Recursive = true,
            });
            int paths = 0, files = 0;
            foreach (var item in items)
            {
                if (item.IsFolder)
                {
                    continue;
                }

                if (item.Path is not null)
                {
                    item.Path = null;
                    await item.UpdateToRepositoryAsync(ItemUpdateType.None, cancellationToken).ConfigureAwait(false);
                    paths++;
                }

                var saved = Path.Combine(item.GetInternalMetadataPath(), SavedSourcesFileName);
                if (File.Exists(saved))
                {
                    File.Delete(saved);
                    files++;
                }
            }

            Plugin.Instance?.SetSourceModelVersion(PluginConfiguration.CurrentSourceModelVersion);
            _done = true;
            _logger.LogInformation(
                "Passage au modèle de source dynamique : {Items} éléments, {Paths} Path effacés, {Files} sources enregistrées supprimées",
                items.Count,
                paths,
                files);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Passage au modèle de source dynamique reporté : {Error}", ex.GetType().Name);
            return false;
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            for (var attempt = 0; attempt < 10 && !_done; attempt++)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken).ConfigureAwait(false);
                await TryMigrateAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Arrêt du serveur.
        }
    }
}
