using System;
using System.Collections.Generic;
using System.Globalization;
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
/// Canal Odysee PRIVÉ d'un emplacement (ADR-002 §9) : le plugin en enregistre <see cref="ItemIdentity.MaxSlots"/>
/// instances, chacune visible du seul utilisateur affecté à son emplacement (<see cref="IsEnabledFor"/>, filtre de
/// <c>ChannelManager.GetChannelsInternalAsync</c> L219-237, v12.4). Racine : Abonnements, Chaînes, Tendances, Récents,
/// Recherche, Conservées. Tous les Id externes (dossiers fixes compris) sont des HMAC de la portée de l'emplacement
/// (emplacement + génération d'affectation) : non calculables, jamais hérités par un nouvel occupant.
/// <para>
/// Garde : un listage demandé au nom d'un autre utilisateur lève une exception (jamais une liste vide, qui ferait
/// purger les éléments du propriétaire, <c>ChannelManager.cs</c> L755-776) ; <see cref="IHasCacheKey"/> sépare le cache
/// de listage de 3 h par utilisateur et par époque de l'emplacement (spike v0.2 S2).
/// </para>
/// Il implémente <see cref="IDisableMediaSourceDisplay"/> (fournisseur d'images dynamique, ADR-005 §1) et
/// <see cref="IRequiresMediaInfoCallback"/> (source dynamique, ADR-003 §2), jamais <c>ISupportsMediaProbe</c>.
/// </summary>
public sealed class OdyseeChannel : IChannel, IHasCacheKey, IDisableMediaSourceDisplay, IRequiresMediaInfoCallback
{
    private readonly int _slot;
    private readonly FolderCatalog _catalog;
    private readonly RetentionCatalog _retention;
    private readonly ISearchClaimSource _searches;
    private readonly DynamicSourceFactory _sources;
    private readonly CatalogItemMapper _mapper;
    private readonly IOdyseeSettings _settings;
    private readonly IItemIdentityProvider _identity;
    private readonly UserSlotStore _slots;
    private readonly ILogger<OdyseeChannel> _logger;
    private readonly CreatorFolders? _creators;
    private readonly SlotAssignment? _assignment;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeChannel"/> class.
    /// </summary>
    /// <param name="slot">Emplacement (0 à 31).</param>
    /// <param name="catalog">Contenu des dossiers (tendances, récents).</param>
    /// <param name="retention">Contenu du dossier Conservées.</param>
    /// <param name="searches">Résultats des recherches en mémoire.</param>
    /// <param name="sources">Fabrique de la source dynamique.</param>
    /// <param name="settings">Réglages.</param>
    /// <param name="identity">Identité des éléments.</param>
    /// <param name="slots">Emplacements.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    /// <param name="creators">Dossiers de chaînes, « Abonnements » (null : dossiers vides, tests de l'étape A).</param>
    /// <param name="assignment">Affectation des emplacements (null : aucune affectation, seul un emplacement existant
    /// ouvre le canal).</param>
    public OdyseeChannel(
        int slot,
        FolderCatalog catalog,
        RetentionCatalog retention,
        ISearchClaimSource searches,
        DynamicSourceFactory sources,
        IOdyseeSettings settings,
        IItemIdentityProvider identity,
        UserSlotStore slots,
        ILogger<OdyseeChannel> logger,
        TimeProvider? timeProvider = null,
        CreatorFolders? creators = null,
        SlotAssignment? assignment = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, ItemIdentity.MaxSlots);
        _slot = slot;
        _identity = identity;
        _catalog = catalog;
        _retention = retention;
        _searches = searches;
        _sources = sources;
        _settings = settings;
        _slots = slots;
        _mapper = new CatalogItemMapper(identity, settings, timeProvider);
        _logger = logger;
        _creators = creators;
        _assignment = assignment;
    }

    /// <summary>Gets l'emplacement du canal.</summary>
    public int Slot => _slot;

    /// <inheritdoc />
    /// <remarks>Nom de fournisseur opaque (<c>odysee-&lt;hex&gt;</c>), jamais le nom affiché « Odysee » (spike S1).</remarks>
    public string Name => _slots.ProviderName(_slot);

    /// <inheritdoc />
    /// <remarks>Copied to the channel entity at every refresh (<c>ChannelManager.cs</c> L500, v12.4).</remarks>
    public string Description => PluginText.Get(_settings.Language, TextKey.ChannelDescription);

    /// <inheritdoc />
    /// <remarks>
    /// Change le chemin du cache fichier de 3 h de ChannelManager à chaque changement de format. « 8-&lt;langue&gt; » : one sub-folder per hearted channel in « Subscriptions »; the language is part of the version (v0.3.0), so a language change reads every
    /// folder again and the host renames the container folders (<c>ChannelManager.cs</c> L1044-1051, v12.4), Ids
    /// unchanged. « 7 » : plus de classification (v0.3.0, A4 abrogée). « 6 » : chaînes,
    /// abonnements, nom de la chaîne dans la description (v0.2.0 étape B). « 5 » : canaux privés (v0.2.0). « 4 » : source dynamique (lot L7). « 3- » : champs nettoyés (lot L4). « 2- » : Id externes à clé.
    /// </remarks>
    public string DataVersion => "8-" + _settings.Language;

    /// <inheritdoc />
    public string HomePageUrl => "https://odysee.com";

    /// <inheritdoc />
    /// <remarks>
    /// <see cref="ChannelParentalRating.GeneralAudience"/> maps to a null <c>OfficialRating</c> on the channel entity
    /// (<c>ChannelManager.GetOfficialRating</c>, L523-532, v12.4): the channel is unrated since v0.3.0 (A4 revoked).
    /// </remarks>
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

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

    /// <summary>
    /// Clé logique d'un dossier fixe (entre dans son Id externe : ne jamais la changer).
    /// </summary>
    /// <param name="folder">Dossier.</param>
    /// <returns>La clé.</returns>
    public static string FolderKey(PrivateFolder folder) => folder switch
    {
        PrivateFolder.Subscriptions => "subscriptions",
        PrivateFolder.Creators => "creators",
        PrivateFolder.Trending => "trending",
        PrivateFolder.Recent => "recent",
        PrivateFolder.Search => "search",
        PrivateFolder.Kept => "kept",
        _ => throw new ArgumentOutOfRangeException(nameof(folder)),
    };

    /// <summary>
    /// Display name of a fixed folder (never part of an Id).
    /// </summary>
    /// <param name="folder">Folder.</param>
    /// <param name="language">Language (null: English).</param>
    /// <returns>The name.</returns>
    public static string FolderName(PrivateFolder folder, string? language = null) => PluginText.Get(language, folder switch
    {
        PrivateFolder.Subscriptions => TextKey.FolderSubscriptions,
        PrivateFolder.Creators => TextKey.FolderCreators,
        PrivateFolder.Trending => TextKey.FolderTrending,
        PrivateFolder.Recent => TextKey.FolderRecent,
        PrivateFolder.Search => TextKey.FolderSearch,
        PrivateFolder.Kept => TextKey.FolderKept,
        _ => throw new ArgumentOutOfRangeException(nameof(folder)),
    });

    /// <inheritdoc />
    /// <remarks>
    /// Appelé à chaque requête et pour chaque canal (spike S3) : dictionnaire en mémoire, jamais d'exception (elle vaut
    /// « faux » chez l'hôte). Un utilisateur sans emplacement n'en reçoit un que par sa propre requête interactive, s'il
    /// existe, n'est pas désactivé et a accès au canal (<see cref="SlotAssignment"/>, revue v0.2 M3) ; jamais pour un
    /// Guid quelconque passé par une tâche de fond.
    /// </remarks>
    public bool IsEnabledFor(string userId)
    {
        try
        {
            return _settings.Enabled
                && _identity.IsAvailable
                && Guid.TryParse(userId, CultureInfo.InvariantCulture, out var id)
                && id != Guid.Empty
                && (_assignment is not null ? _assignment.SlotFor(id) : _slots.FindSlot(id)) == _slot;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Canal Odysee privé : contrôle d'accès en échec ({ErrorType})", ex.GetType().Name);
            return false;
        }
    }

    /// <inheritdoc />
    /// <remarks>Cache de listage séparé par utilisateur et par époque de l'emplacement (aucun cache servi à un autre).</remarks>
    public string GetCacheKey(string? userId)
        => (userId ?? string.Empty) + "-" + _slots.CacheEpoch(_slot).ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!_settings.Enabled)
        {
            // Interrupteur général coupé (ADR-006 §1) : exception plutôt que liste vide (qui ferait purger les éléments).
            throw new InvalidOperationException("Plugin Odysee désactivé par l'administrateur.");
        }

        if (!_identity.IsAvailable)
        {
            throw new InvalidOperationException("Clé d'identité Odysee indisponible : canal désactivé.");
        }

        var scope = _slots.Scope(_slot) ?? throw new InvalidOperationException("Canal Odysee privé non affecté.");
        if (query.UserId != Guid.Empty && !_slots.IsOwner(_slot, query.UserId))
        {
            // Garde (spike S2) : jamais de liste vide, qui purgerait les éléments du propriétaire.
            _logger.LogDebug("Canal Odysee privé {Slot} : listage refusé (utilisateur non propriétaire)", _slot);
            throw new InvalidOperationException("Canal Odysee privé : accès refusé.");
        }

        if (string.IsNullOrEmpty(query.FolderId))
        {
            return RootFolders(scope);
        }

        IReadOnlyList<CatalogEntry> claims;
        var prefix = new List<ChannelItemInfo>();
        var folder = Resolve(scope, query.FolderId);
        switch (folder)
        {
            case PrivateFolder.Trending:
                claims = await _catalog.GetTrendingAsync(OdyseeConstants.FolderItemCount, cancellationToken).ConfigureAwait(false);
                break;
            case PrivateFolder.Recent:
                claims = await _catalog.GetRecentAsync(OdyseeConstants.FolderItemCount, cancellationToken).ConfigureAwait(false);
                break;
            case PrivateFolder.Kept:
                claims = await _retention.GetEntriesAsync(_slot, scope, cancellationToken).ConfigureAwait(false);
                break;
            case PrivateFolder.Search:
                // Aucun appel Odysee : la matérialisation a déjà retenu les claims. Après un redémarrage, liste vide :
                // les résultats sont purgés (les vidéos regardées passent dans Conservées). Le sous-dossier « Chaînes
                // trouvées » est toujours présent (jamais purgé), même vide.
                claims = _searches.ClaimsForSlot(_slot);
                if (_creators is not null)
                {
                    prefix.Add(_creators.FoundFolder(scope));
                }

                break;
            case PrivateFolder.Creators:
                // Registre seul : aucun appel Odysee.
                return Folders(_creators?.ListCreators(_slot, scope));
            case PrivateFolder.Subscriptions when _creators is not null:
                // One sub-folder per hearted channel (v0.3.0), no Odysee call. Host task without a user: the slot owner
                // (never an empty list, which would purge).
                var owner = query.UserId != Guid.Empty
                    ? query.UserId
                    : _creators.OwnerOf(_slot) ?? throw new InvalidOperationException("Private Odysee channel: owner not found.");
                return Folders(_creators.ListSubscriptions(_slot, scope, owner));
            case null when _creators is not null && string.Equals(query.FolderId, _creators.FoundFolderId(scope), StringComparison.Ordinal):
                return Folders(_creators.ListFound(_slot, scope));
            case null when _creators?.ResolveCreator(_slot, scope, query.FolderId) is { } channelClaimId:
                claims = await _creators.GetCreatorVideosAsync(channelClaimId, cancellationToken).ConfigureAwait(false);
                break;
            case null when _creators?.ResolveSubscription(_slot, scope, query.FolderId) is { } subscribedClaimId:
                claims = await _creators.GetCreatorVideosAsync(subscribedClaimId, cancellationToken).ConfigureAwait(false);
                break;
            default:
                // Dossier inconnu ou d'une génération antérieure : vide.
                return new ChannelItemResult { Items = Array.Empty<ChannelItemInfo>(), TotalRecordCount = 0 };
        }

        if (_creators is not null && claims.Count > 0)
        {
            // Chaînes rencontrées : enregistrées dans le registre de CET emplacement seulement.
            _creators.Observe(_slot, claims);
            await _creators.FlushAsync(_slot, cancellationToken).ConfigureAwait(false);
        }

        // En cas d'échec Odysee, OdyseeApiException remonte volontairement : un résultat vide ferait purger
        // les éléments existants du dossier par ChannelManager (deadIds).
        var items = _mapper.Map(claims, scope);
        items.InsertRange(0, prefix);
        _logger.LogDebug("Canal Odysee privé {Slot}, dossier {Folder} : {Count} éléments", _slot, folder, items.Count);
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

    private PrivateFolder? Resolve(string scope, string folderId)
    {
        foreach (var folder in Enum.GetValues<PrivateFolder>())
        {
            if (string.Equals(folderId, _identity.GetSlotFolderExternalId(scope, FolderKey(folder)), StringComparison.Ordinal))
            {
                return folder;
            }
        }

        return null;
    }

    private static ChannelItemResult Folders(List<ChannelItemInfo>? items)
        => items is null
            ? new ChannelItemResult { Items = Array.Empty<ChannelItemInfo>(), TotalRecordCount = 0 }
            : new ChannelItemResult { Items = items, TotalRecordCount = items.Count };

    private ChannelItemResult RootFolders(string scope)
    {
        var items = new List<ChannelItemInfo>();
        foreach (var folder in Enum.GetValues<PrivateFolder>())
        {
            items.Add(new ChannelItemInfo
            {
                Id = _identity.GetSlotFolderExternalId(scope, FolderKey(folder)),
                Name = FolderName(folder, _settings.Language),
                Type = ChannelItemType.Folder,
                FolderType = ChannelFolderType.Container,
            });
        }

        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }
}
