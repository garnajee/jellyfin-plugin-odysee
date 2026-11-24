using System;
using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Détermine si un élément appartient à un canal Odysee du plugin : son <c>ChannelId</c> est l'un des canaux privés
/// (v0.2.0, ADR-002 §9). Le canal partagé de v0.1.0 n'en fait plus partie (migré).
/// </summary>
public sealed class OdyseeItemLookup
{
    private readonly ILibraryManager _libraryManager;
    private readonly PrivateChannelDirectory _directory;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeItemLookup"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="directory">Canaux privés.</param>
    public OdyseeItemLookup(ILibraryManager libraryManager, PrivateChannelDirectory directory)
    {
        _libraryManager = libraryManager;
        _directory = directory;
    }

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
    public bool IsForeign(BaseItem? item, Guid? userId) => _directory.IsForeign(_directory.SlotOfItem(item), userId);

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

        var slot = _directory.SlotOfChannel(id) ?? _directory.Slots.SlotOfPlaylist(id) ?? _directory.SlotOfItem(_libraryManager.GetItemById(id));
        return _directory.IsForeign(slot, userId);
    }

    /// <summary>
    /// Indique si un élément décrit par son Id et son canal (DTO) appartient au canal privé d'un autre utilisateur.
    /// </summary>
    /// <param name="id">Id de l'élément.</param>
    /// <param name="channelId">Canal de l'élément.</param>
    /// <param name="userId">Utilisateur du principal.</param>
    /// <returns>Vrai si interdit.</returns>
    public bool IsForeignDto(Guid id, Guid? channelId, Guid? userId)
        => _directory.IsForeign((channelId is { } c ? _directory.SlotOfChannel(c) : null) ?? _directory.SlotOfChannel(id) ?? _directory.Slots.SlotOfPlaylist(id), userId);
}
