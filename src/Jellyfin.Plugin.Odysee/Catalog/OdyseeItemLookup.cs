using System;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Détermine si un élément appartient à un canal Odysee du plugin : son <c>ChannelId</c> est l'un des canaux privés
/// (v0.2.0, ADR-002 §9). Le canal partagé de v0.1.0 n'en fait plus partie (migré).
/// </summary>
public sealed class OdyseeItemLookup
{
    private static readonly string[] _fixedFolderKeys = Enum.GetValues<PrivateFolder>()
        .Select(OdyseeChannel.FolderKey)
        .Append(ItemIdentity.FoundChannelsFolderKey)
        .ToArray();

    private readonly ILibraryManager _libraryManager;
    private readonly PrivateChannelDirectory _directory;
    private readonly IItemIdentityVerifier? _verifier;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeItemLookup"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="directory">Canaux privés.</param>
    /// <param name="verifier">Vérification des Id externes (null : aucune vérification de portée, tests).</param>
    public OdyseeItemLookup(ILibraryManager libraryManager, PrivateChannelDirectory directory, IItemIdentityVerifier? verifier = null)
    {
        _libraryManager = libraryManager;
        _directory = directory;
        _verifier = verifier;
    }

    /// <summary>Gets a value indicating whether les Id externes sont vérifiés pour la portée courante.</summary>
    internal bool VerifiesScope => _verifier is not null;

    /// <summary>Gets les canaux privés.</summary>
    public PrivateChannelDirectory Directory => _directory;

    /// <summary>
    /// Indique si un Id de canal est celui d'un canal privé du plugin.
    /// </summary>
    /// <param name="channelId">Id du canal.</param>
    /// <returns>Vrai si c'est un canal du plugin.</returns>
    public bool IsOdyseeChannel(Guid channelId) => _directory.SlotOfChannel(channelId) is not null;

    /// <summary>
    /// Portée d'identité courante de l'emplacement du canal d'un élément (null : pas un élément d'un canal affecté).
    /// </summary>
    /// <param name="item">Élément.</param>
    /// <returns>La portée.</returns>
    public string? ScopeOf(BaseItem? item)
        => item is not null && _directory.SlotOfChannel(item.ChannelId) is { } slot ? _directory.Slots.Scope(slot) : null;

    /// <summary>
    /// Renvoie l'élément s'il appartient à un canal Odysee du plugin, sinon null.
    /// </summary>
    /// <param name="itemId">Identifiant.</param>
    /// <returns>L'élément ou null.</returns>
    public BaseItem? GetOdyseeItem(Guid itemId)
    {
        if (itemId.Equals(Guid.Empty))
        {
            return null;
        }

        var item = _libraryManager.GetItemById(itemId);
        return item is not null && IsOdyseeChannel(item.ChannelId) ? item : null;
    }

    /// <summary>
    /// Retrouve un élément vidéo des canaux Odysee par son Id externe (rappel dynamique, ADR-003 §2). L'Id externe
    /// dépend de l'emplacement : un seul élément au plus. L'authenticité est vérifiée par l'appelant.
    /// </summary>
    /// <param name="externalId">Id externe.</param>
    /// <returns>L'élément ou null.</returns>
    public BaseItem? FindByExternalId(string externalId)
    {
        var channels = _directory.ChannelIds;
        if (string.IsNullOrEmpty(externalId) || channels.Count == 0)
        {
            return null;
        }

        return _libraryManager.GetItemList(new InternalItemsQuery
        {
            ChannelIds = channels.ToArray(),
            ExternalId = externalId,
            IncludeItemTypes = new[] { BaseItemKind.Video },
            Recursive = true,
            Limit = 2,
        }).FirstOrDefault(i => !i.IsFolder && string.Equals(i.ExternalId, externalId, StringComparison.Ordinal) && IsOdyseeChannel(i.ChannelId));
    }

    /// <summary>
    /// Indique si un élément (ou un canal) appartient au canal privé d'un autre utilisateur.
    /// </summary>
    /// <param name="item">Élément.</param>
    /// <param name="userId">Utilisateur du principal (null : anonyme ou clé API, toujours étranger).</param>
    /// <returns>Vrai si l'utilisateur n'en est pas le propriétaire.</returns>
    public bool IsForeign(BaseItem? item, Guid? userId)
    {
        var slot = _directory.SlotOfItem(item);
        return _directory.IsForeign(slot, userId) || (slot is { } s && !IsOfCurrentScope(item!, s));
    }

    /// <summary>
    /// Indique si un Id (canal, dossier ou élément) appartient au canal privé d'un autre utilisateur. Un Id de canal
    /// privé est reconnu sans accès à la base.
    /// </summary>
    /// <param name="id">Id.</param>
    /// <param name="userId">Utilisateur du principal.</param>
    /// <returns>Vrai si interdit.</returns>
    public bool IsForeignId(Guid id, Guid? userId)
    {
        if (id == Guid.Empty || _directory.ChannelIds.Count == 0)
        {
            return false;
        }

        if ((_directory.SlotOfChannel(id) ?? _directory.Slots.SlotOfPlaylist(id)) is { } direct)
        {
            return _directory.IsForeign(direct, userId);
        }

        return IsForeign(_libraryManager.GetItemById(id), userId);
    }

    /// <summary>
    /// Indique si un élément décrit par son Id et son canal (DTO) appartient au canal privé d'un autre utilisateur.
    /// </summary>
    /// <param name="id">Id de l'élément.</param>
    /// <param name="channelId">Canal de l'élément.</param>
    /// <param name="userId">Utilisateur du principal.</param>
    /// <returns>Vrai si interdit.</returns>
    public bool IsForeignDto(Guid id, Guid? channelId, Guid? userId)
    {
        var inChannel = channelId is { } c ? _directory.SlotOfChannel(c) : null;
        var slot = inChannel ?? _directory.SlotOfChannel(id) ?? _directory.Slots.SlotOfPlaylist(id);
        if (_directory.IsForeign(slot, userId))
        {
            return true;
        }

        // Élément du canal de son propriétaire : vérifié pour la portée courante (ligne d'un occupant précédent).
        return inChannel is { } s && _verifier is not null && !IsOfCurrentScope(_libraryManager.GetItemById(id), s);
    }

    /// <summary>
    /// Défense en profondeur (revue v0.2, M1 e) : un élément d'un canal privé dont l'Id externe ne se vérifie pas pour
    /// la portée COURANTE de l'emplacement (ligne d'un occupant précédent restée en base) n'appartient à personne.
    /// Vidéos (claim), dossiers de chaîne et dossiers fixes sont vérifiés ; le canal et la playlist d'historique, hors
    /// du canal, ne le sont pas.
    /// </summary>
    private bool IsOfCurrentScope(BaseItem? item, int slot)
    {
        // L'entité canal elle-même (Jellyfin lui donne pour ChannelId son propre Id, ChannelManager.cs, v12.4) n'est
        // pas un enfant de la portée : la vérifier comme dossier fixe la rendrait invisible à son propriétaire
        // (régression constatée en conteneur, validation v0.2, D1).
        if (_verifier is null || item is null || item.Id == item.ChannelId || _directory.SlotOfChannel(item.ChannelId) != slot)
        {
            return true;
        }

        if (_directory.Slots.Scope(slot) is not { } scope)
        {
            return false;
        }

        if (!item.IsFolder)
        {
            return item.ProviderIds.TryGetValue(ItemIdentity.ProviderKey, out var claimId) && _verifier.IsAuthentic(item.ExternalId, claimId, scope);
        }

        if (item.ProviderIds.TryGetValue(OdyseeConstants.ChannelProviderKey, out var channelClaimId))
        {
            return _verifier.IsAuthenticChannelFolder(item.ExternalId, channelClaimId, scope);
        }

        return _fixedFolderKeys.Any(key => _verifier.IsAuthenticSlotFolder(item.ExternalId, scope, key));
    }
}
