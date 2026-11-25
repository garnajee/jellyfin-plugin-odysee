using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Domain;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Opérations de l'hôte pour les favoris (cœur Jellyfin) des dossiers de chaînes : le plugin ne crée AUCUN système de
/// favoris parallèle, il lit <c>IUserDataManager</c>.
/// </summary>
public interface IChannelFavoritesHost
{
    /// <summary>Propriétaire d'un emplacement (tâches de l'hôte sans utilisateur).</summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>L'utilisateur, ou null.</returns>
    Guid? OwnerOf(int slot);

    /// <summary>Cœur Jellyfin d'un dossier de chaîne du canal d'un emplacement.</summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="owner">Propriétaire.</param>
    /// <param name="folderExternalId">Id externe du dossier.</param>
    /// <returns>La valeur, ou null si le dossier (ou l'utilisateur) n'existe pas en base.</returns>
    bool? IsFavorite(int slot, Guid owner, string folderExternalId);
}

/// <summary>
/// Dossiers « Chaînes », « Abonnements », dossier d'une chaîne et sous-dossier « Chaînes trouvées » d'un canal privé
/// (v0.2.0 étape B, ADR-002 §10). Une chaîne est un dossier ordinaire (<see cref="ChannelFolderType.Container"/>, jamais
/// <c>MusicArtist</c> : spike S5), d'Id externe <c>HMAC(clé d'identité, portée, "channel:" + claim_id)</c>, nommé par
/// son titre nettoyé, avec le claim_id dans <c>ProviderIds[OdyseeChannel]</c>. Son contenu : ses dernières vidéos
/// gratuites (<see cref="FolderCatalog.GetChannelVideosAsync"/>).
/// </summary>
public sealed class CreatorFolders
{
    /// <summary>Maximum number of channel sub-folders in « Subscriptions » (sorted by name, then bounded).</summary>
    public const int MaxSubscriptionFolders = FolderCatalog.MaxSubscribedChannels;

    private readonly ChannelRegistries _registries;
    private readonly FolderCatalog _catalog;
    private readonly ChannelCatalog _channels;
    private readonly IItemIdentityProvider _identity;
    private readonly IChannelFavoritesHost _favorites;
    private readonly ISearchClaimSource _searches;
    private readonly TimeProvider _time;
    private readonly IOdyseeSettings? _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="CreatorFolders"/> class.
    /// </summary>
    /// <param name="registries">Registres des chaînes.</param>
    /// <param name="catalog">Catalogue des vidéos.</param>
    /// <param name="channels">Catalogue des chaînes.</param>
    /// <param name="identity">Identité des éléments.</param>
    /// <param name="favorites">Favoris Jellyfin.</param>
    /// <param name="searches">Recherches vivantes (chaînes trouvées).</param>
    /// <param name="time">Horloge.</param>
    /// <param name="settings">Settings (language of the folder names; null: English).</param>
    public CreatorFolders(
        ChannelRegistries registries,
        FolderCatalog catalog,
        ChannelCatalog channels,
        IItemIdentityProvider identity,
        IChannelFavoritesHost favorites,
        ISearchClaimSource searches,
        TimeProvider time,
        IOdyseeSettings? settings = null)
    {
        _settings = settings;
        _registries = registries;
        _catalog = catalog;
        _channels = channels;
        _identity = identity;
        _favorites = favorites;
        _searches = searches;
        _time = time;
    }

    /// <summary>
    /// Id externe du dossier d'une chaîne dans une portée.
    /// </summary>
    /// <param name="scope">Portée de l'emplacement.</param>
    /// <param name="channelClaimId">claim_id de la chaîne.</param>
    /// <returns>L'Id externe.</returns>
    public string CreatorFolderId(string scope, string channelClaimId)
        => _identity.GetSlotFolderExternalId(scope, ItemIdentity.CreatorFolderKey(channelClaimId));

    /// <summary>
    /// External Id of the sub-folder of a hearted channel in « Subscriptions » (distinct from its folder in « Channels »).
    /// </summary>
    /// <param name="scope">Slot scope.</param>
    /// <param name="channelClaimId">Channel claim_id.</param>
    /// <returns>The external Id.</returns>
    public string SubscriptionFolderId(string scope, string channelClaimId)
        => _identity.GetSlotFolderExternalId(scope, ItemIdentity.SubscriptionFolderKey(channelClaimId));

    /// <summary>
    /// Id externe du sous-dossier « Chaînes trouvées ».
    /// </summary>
    /// <param name="scope">Portée.</param>
    /// <returns>L'Id externe.</returns>
    public string FoundFolderId(string scope) => _identity.GetSlotFolderExternalId(scope, ItemIdentity.FoundChannelsFolderKey);

    /// <summary>
    /// Enregistre les chaînes signataires de vidéos listées dans le canal d'un emplacement.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="entries">Entrées listées.</param>
    public void Observe(int slot, IReadOnlyList<CatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var registry = _registries.For(slot);
        var now = _time.GetUtcNow();
        foreach (var channel in entries.Select(e => e.Claim.SigningChannel))
        {
            if (channel is not null && ClaimAccessGuard.IsClaimId(channel.ClaimId))
            {
                registry.Touch(channel.ClaimId!, string.IsNullOrWhiteSpace(channel.Value?.Title) ? channel.Name : channel.Value!.Title, now);
            }
        }

        _channels.RememberSigningThumbnails(entries);
    }

    /// <summary>
    /// Enregistre des chaînes trouvées par une recherche.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="found">Chaînes retenues par la garde.</param>
    public void ObserveChannels(int slot, IEnumerable<ChannelCandidate> found)
    {
        ArgumentNullException.ThrowIfNull(found);
        var registry = _registries.For(slot);
        var now = _time.GetUtcNow();
        foreach (var channel in found)
        {
            registry.Touch(channel.ClaimId, channel.RawTitle, now);
        }
    }

    /// <summary>Persiste le registre d'un emplacement.</summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Une tâche.</returns>
    public Task FlushAsync(int slot, CancellationToken cancellationToken) => _registries.For(slot).FlushAsync(cancellationToken);

    /// <summary>
    /// Contenu du dossier « Chaînes » : registre seul, aucun appel Odysee.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="scope">Portée.</param>
    /// <returns>Les dossiers de chaînes.</returns>
    public List<ChannelItemInfo> ListCreators(int slot, string scope)
        => _registries.For(slot).Channels.Select(c => ToFolder(CreatorFolderId(scope, c.ClaimId), c.ClaimId, c.Title)).ToList();

    /// <summary>
    /// Contenu du sous-dossier « Chaînes trouvées » : chaînes des recherches vivantes de l'emplacement (mémoire seulement).
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="scope">Portée.</param>
    /// <returns>Les dossiers de chaînes.</returns>
    public List<ChannelItemInfo> ListFound(int slot, string scope)
    {
        var registry = _registries.For(slot);
        return _searches.ChannelsForSlot(slot)
            .Select(c => ToFolder(CreatorFolderId(scope, c.ClaimId), c.ClaimId, registry.Find(c.ClaimId)?.Title ?? c.RawTitle))
            .ToList();
    }

    /// <summary>
    /// Élément du sous-dossier « Chaînes trouvées » (toujours présent dans « Recherche », même vide : jamais d'éviction).
    /// </summary>
    /// <param name="scope">Portée.</param>
    /// <returns>Le dossier.</returns>
    public ChannelItemInfo FoundFolder(string scope) => new()
    {
        Id = FoundFolderId(scope),
        Name = PluginText.Get(_settings?.Language, TextKey.FoundChannels),
        Type = ChannelItemType.Folder,
        FolderType = ChannelFolderType.Container,
    };

    /// <summary>
    /// Retrouve la chaîne d'un Id externe de dossier (registre et recherches vivantes de l'emplacement seulement).
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="scope">Portée.</param>
    /// <param name="folderId">Id externe demandé.</param>
    /// <returns>Le claim_id de la chaîne, ou null.</returns>
    public string? ResolveCreator(int slot, string scope, string folderId)
    {
        if (string.IsNullOrEmpty(folderId))
        {
            return null;
        }

        var candidates = _registries.For(slot).Channels.Select(c => c.ClaimId)
            .Concat(_searches.ChannelsForSlot(slot).Select(c => c.ClaimId))
            .Distinct(StringComparer.Ordinal);
        foreach (var id in candidates)
        {
            if (string.Equals(folderId, CreatorFolderId(scope, id), StringComparison.Ordinal))
            {
                return id;
            }
        }

        return null;
    }

    /// <summary>
    /// Dernières vidéos gratuites d'une chaîne.
    /// </summary>
    /// <param name="channelClaimId">claim_id de la chaîne.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Les claims gardés.</returns>
    public Task<IReadOnlyList<CatalogEntry>> GetCreatorVideosAsync(string channelClaimId, CancellationToken cancellationToken)
        => _catalog.GetChannelVideosAsync(new[] { channelClaimId }, OdyseeConstants.FolderItemCount, cancellationToken);

    /// <summary>
    /// Propriétaire d'un emplacement (listages de l'hôte sans utilisateur).
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>L'utilisateur, ou null.</returns>
    public Guid? OwnerOf(int slot) => _favorites.OwnerOf(slot);

    /// <summary>
    /// Rafraîchit le reflet des cœurs Jellyfin du propriétaire sur les chaînes connues (un dossier absent de la base
    /// garde sa dernière valeur connue), puis rend les favorites.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="scope">Portée.</param>
    /// <param name="owner">Propriétaire.</param>
    /// <returns>Les claim_id des chaînes favorites, triés.</returns>
    public IReadOnlyList<string> SyncFavorites(int slot, string scope, Guid owner)
    {
        var registry = _registries.For(slot);
        foreach (var channel in registry.Channels)
        {
            if (_favorites.IsFavorite(slot, owner, CreatorFolderId(scope, channel.ClaimId)) is bool favorite)
            {
                registry.SetFavorite(channel.ClaimId, favorite);
            }
        }

        return registry.Favorites;
    }

    /// <summary>
    /// Content of « Subscriptions » (v0.3.0): one sub-folder per channel hearted by the owner (Jellyfin heart on the
    /// channel folder, read through the host), sorted by name, at most <see cref="MaxSubscriptionFolders"/>. No Odysee
    /// call: each sub-folder lists its own videos when opened.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="scope">Scope.</param>
    /// <param name="owner">Owner.</param>
    /// <returns>The sub-folders.</returns>
    public List<ChannelItemInfo> ListSubscriptions(int slot, string scope, Guid owner)
    {
        var registry = _registries.For(slot);
        return SyncFavorites(slot, scope, owner)
            .Select(id => ToFolder(SubscriptionFolderId(scope, id), id, registry.Find(id)?.Title))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Id, StringComparer.Ordinal)
            .Take(MaxSubscriptionFolders)
            .ToList();
    }

    /// <summary>
    /// Finds the hearted channel of a « Subscriptions » sub-folder Id (current reflection of the hearts of the slot only:
    /// a channel whose heart was removed no longer resolves).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="scope">Scope.</param>
    /// <param name="folderId">Requested external Id.</param>
    /// <returns>The channel claim_id, or null.</returns>
    public string? ResolveSubscription(int slot, string scope, string folderId)
    {
        if (string.IsNullOrEmpty(folderId))
        {
            return null;
        }

        foreach (var id in _registries.For(slot).Favorites)
        {
            if (string.Equals(folderId, SubscriptionFolderId(scope, id), StringComparison.Ordinal))
            {
                return id;
            }
        }

        return null;
    }

    /// <summary>
    /// Reflète un cœur enregistré par Jellyfin sur un dossier de chaîne authentique de l'emplacement.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="scope">Portée courante.</param>
    /// <param name="channelClaimId">claim_id lu dans <c>ProviderIds</c>.</param>
    /// <param name="externalId">Id externe de l'élément.</param>
    /// <param name="name">Nom affiché du dossier (titre déjà nettoyé), si la chaîne a quitté le registre.</param>
    /// <param name="favorite">Cœur.</param>
    /// <returns>Vrai si le reflet a changé (« Abonnements » doit être relu).</returns>
    public bool OnFavoriteSaved(int slot, string scope, string? channelClaimId, string? externalId, string? name, bool favorite)
    {
        if (!ClaimAccessGuard.IsClaimId(channelClaimId) || string.IsNullOrEmpty(externalId)
            || !string.Equals(externalId, CreatorFolderId(scope, channelClaimId!), StringComparison.Ordinal))
        {
            return false;
        }

        var registry = _registries.For(slot);
        if (registry.Find(channelClaimId!) is null)
        {
            registry.Touch(channelClaimId!, name, _time.GetUtcNow());
        }

        return registry.SetFavorite(channelClaimId!, favorite);
    }

    private ChannelItemInfo ToFolder(string externalId, string claimId, string? title)
    {
        var name = TextSanitizer.SanitizeLine(title, ChannelRegistry.MaxTitleLength);
        return new ChannelItemInfo
        {
            Id = externalId,
            Name = name.Length > 0 ? name : PluginText.Get(_settings?.Language, TextKey.UntitledChannel),
            Type = ChannelItemType.Folder,
            FolderType = ChannelFolderType.Container,

            // ImageUrl jamais renseignée (ADR-005 §1) : miniature servie par OdyseeImageProvider après vérification.
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [OdyseeConstants.ChannelProviderKey] = claimId },
        };
    }
}
