using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Playback;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Canal « Odysee » : dossiers Tendances et Récents ; dossiers cachés « search:&lt;terme&gt; » (recherche, lot L5) et
/// « retention:&lt;n&gt; » (conservation). Il implémente <see cref="IDisableMediaSourceDisplay"/> : sans lui l'hôte
/// n'appelle pas le fournisseur d'images dynamique pour les éléments du canal (ADR-005 §1, VÉRIFIÉ L0.5). Il
/// implémente <see cref="IRequiresMediaInfoCallback"/> (source dynamique, ADR-003 §2, VÉRIFIÉ L0.1) et jamais
/// <c>ISupportsMediaProbe</c> (ffprobe distant, ADR-002 §6 bis).
/// </summary>
public sealed class OdyseeChannel : IChannel, IDisableMediaSourceDisplay, IRequiresMediaInfoCallback
{
    /// <summary>Identifiant du dossier Tendances.</summary>
    public const string TrendingFolderId = ItemIdentity.TrendingFolderId;

    /// <summary>Identifiant du dossier Récents.</summary>
    public const string RecentFolderId = ItemIdentity.RecentFolderId;

    /// <summary>Préfixe des dossiers de recherche (jamais listés à la racine).</summary>
    public const string SearchFolderPrefix = ItemIdentity.SearchFolderPrefix;

    private readonly FolderCatalog _catalog;
    private readonly RetentionCatalog _retention;
    private readonly ISearchClaimSource _searches;
    private readonly DynamicSourceFactory _sources;
    private readonly CatalogItemMapper _mapper;
    private readonly IOdyseeSettings _settings;
    private readonly IItemIdentityProvider _identity;
    private readonly ILogger<OdyseeChannel> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeChannel"/> class.
    /// </summary>
    /// <param name="catalog">Contenu des dossiers (tendances, récents, recherche, conservation).</param>
    /// <param name="retention">Contenu du dossier de conservation.</param>
    /// <param name="searches">Dossiers de recherche en mémoire (le terme n'existe que là).</param>
    /// <param name="sources">Fabrique de la source dynamique.</param>
    /// <param name="settings">Réglages.</param>
    /// <param name="identity">Identité des éléments (Id externes à clé secrète).</param>
    /// <param name="logger">Journal.</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    public OdyseeChannel(FolderCatalog catalog, RetentionCatalog retention, ISearchClaimSource searches, DynamicSourceFactory sources, IOdyseeSettings settings, IItemIdentityProvider identity, ILogger<OdyseeChannel> logger, TimeProvider? timeProvider = null)
    {
        _identity = identity;
        _catalog = catalog;
        _retention = retention;
        _searches = searches;
        _sources = sources;
        _settings = settings;
        _mapper = new CatalogItemMapper(identity, settings, timeProvider);
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => OdyseeConstants.ChannelName;

    /// <inheritdoc />
    public string Description => "Vidéos gratuites d'Odysee, lecture directe sans transcodage.";

    /// <inheritdoc />
    /// <remarks>
    /// Change le chemin du cache fichier de 3 h de ChannelManager à chaque changement de format, pour ne pas servir un
    /// listage en cache de l'ancien format. « 4 » : source dynamique, plus aucune source enregistrée (lot L7).
    /// « 3- » : champs nettoyés, plus d'ImageUrl, éléments indisponibles (lot L4). « 2- » : Id externes à clé secrète.
    /// </remarks>
    public string DataVersion => "4";

    /// <inheritdoc />
    public string HomePageUrl => "https://odysee.com";

    /// <inheritdoc />
    public ChannelParentalRating ParentalRating => MapParentalRating(_settings.OfficialRating);

    /// <inheritdoc />
    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        ContentTypes = new List<ChannelMediaContentType> { ChannelMediaContentType.Clip },
        MediaTypes = new List<ChannelMediaType> { ChannelMediaType.Video },
        MaxPageSize = OdyseeConstants.FolderItemCount,
        SupportsContentDownloading = false,
        SupportsSortOrderToggle = false,
        DefaultSortFields = new List<ChannelItemSortField>(),
    };

    /// <inheritdoc />
    /// <remarks>Faux tant que la clé d'identité est indisponible (jamais régénérée silencieusement).</remarks>
    public bool IsEnabledFor(string userId) => _settings.Enabled && _identity.IsAvailable;

    /// <inheritdoc />
    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var folderId = query.FolderId;

        if (!_settings.Enabled)
        {
            // Interrupteur général coupé (ADR-006 §1) : exception plutôt que liste vide (qui ferait purger les éléments).
            throw new InvalidOperationException("Plugin Odysee désactivé par l'administrateur.");
        }

        if (!_identity.IsAvailable)
        {
            // Exception plutôt que liste vide : une liste vide ferait purger les éléments existants (deadIds).
            throw new InvalidOperationException("Clé d'identité Odysee indisponible : canal désactivé.");
        }

        if (string.IsNullOrEmpty(folderId))
        {
            return RootFolders();
        }

        IReadOnlyList<CatalogEntry> claims;
        if (string.Equals(folderId, TrendingFolderId, StringComparison.Ordinal))
        {
            claims = await _catalog.GetTrendingAsync(OdyseeConstants.FolderItemCount, cancellationToken).ConfigureAwait(false);
        }
        else if (string.Equals(folderId, RecentFolderId, StringComparison.Ordinal))
        {
            claims = await _catalog.GetRecentAsync(OdyseeConstants.FolderItemCount, cancellationToken).ConfigureAwait(false);
        }
        else if (folderId.StartsWith(ItemIdentity.RetentionFolderPrefix, StringComparison.Ordinal))
        {
            // Le suffixe de génération est ignoré : seul le préfixe est analysé (ADR-002 §3 bis).
            claims = await _retention.GetEntriesAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (folderId.StartsWith(SearchFolderPrefix, StringComparison.Ordinal) && folderId.Length > SearchFolderPrefix.Length)
        {
            // Aucun appel Odysee : la matérialisation a déjà retenu les claims. Sans entrée (redémarrage, purge), liste
            // vide : les enfants sont purgés, acceptable pour une recherche (ADR-002 §7).
            claims = _searches.ResolveClaims(folderId[SearchFolderPrefix.Length..]) ?? Array.Empty<CatalogEntry>();
        }
        else
        {
            return new ChannelItemResult { Items = Array.Empty<ChannelItemInfo>(), TotalRecordCount = 0 };
        }

        // En cas d'échec Odysee, OdyseeApiException remonte volontairement : un résultat vide ferait purger
        // les éléments existants du dossier par ChannelManager (deadIds).
        var items = MapClaims(claims);
        _logger.LogDebug("Dossier {Folder} : {Count} éléments", folderId.StartsWith(SearchFolderPrefix, StringComparison.Ordinal) ? "search" : folderId.StartsWith(ItemIdentity.RetentionFolderPrefix, StringComparison.Ordinal) ? "retention" : folderId, items.Count);
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    /// <inheritdoc />
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
        => Task.FromResult(new DynamicImageResponse { HasImage = false });

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();

    /// <inheritdoc />
    /// <remarks>
    /// Appelé sans utilisateur par l'hôte, résultat mis en cache 5 min par Id externe (<c>ChannelManager.cs</c>
    /// L404-416, v12.4). Aucun appel réseau sans réservation (ADR-003 §2).
    /// </remarks>
    public Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
        => _sources.GetMediaSourcesAsync(id, cancellationToken);

    internal List<ChannelItemInfo> MapClaims(IReadOnlyList<CatalogEntry> entries)
        => _mapper.Map(entries);

    /// <summary>
    /// Classification du canal correspondant à la classification des éléments (ADR-002 §5).
    /// </summary>
    /// <param name="officialRating">Classification configurée.</param>
    /// <returns>La classification du canal ; PG-13 si la valeur n'est pas reconnue.</returns>
    internal static ChannelParentalRating MapParentalRating(string? officialRating)
        => officialRating?.Trim().ToUpperInvariant() switch
        {
            "G" or "TV-G" or "TV-Y" => ChannelParentalRating.GeneralAudience,
            "PG" or "TV-PG" or "TV-Y7" => ChannelParentalRating.UsPG,
            "R" or "TV-MA" => ChannelParentalRating.UsR,
            "NC-17" or "X" or "XXX" => ChannelParentalRating.Adult,
            _ => ChannelParentalRating.UsPG13,
        };

    private static ChannelItemResult RootFolders() => new()
    {
        Items = new List<ChannelItemInfo>
        {
            new() { Id = TrendingFolderId, Name = "Tendances", Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Container },
            new() { Id = RecentFolderId, Name = "Récents", Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Container },
        },
        TotalRecordCount = 2,
    };
}
