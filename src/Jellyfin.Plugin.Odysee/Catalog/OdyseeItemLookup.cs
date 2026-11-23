using System;
using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Détermine si un élément appartient au canal Odysee.
/// </summary>
public sealed class OdyseeItemLookup
{
    private readonly ILibraryManager _libraryManager;
    private Guid? _channelId;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeItemLookup"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    public OdyseeItemLookup(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;
    }

    /// <summary>
    /// Gets l'Id interne du canal : <c>GetNewItemId("Channel " + Name, typeof(Channel))</c>
    /// (ChannelManager.GetInternalChannelId, v12.4 L604-609).
    /// </summary>
    public Guid ChannelId => _channelId ??= _libraryManager.GetNewItemId(
        "Channel " + OdyseeConstants.ChannelName,
        typeof(MediaBrowser.Controller.Channels.Channel));

    /// <summary>
    /// Renvoie l'élément s'il appartient au canal Odysee, sinon null.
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
        return item is not null && item.ChannelId.Equals(ChannelId) ? item : null;
    }

    /// <summary>
    /// Retrouve un élément vidéo du canal Odysee par son Id externe (rappel dynamique, ADR-003 §2). L'authenticité
    /// (HMAC du claim) est vérifiée par l'appelant.
    /// </summary>
    /// <param name="externalId">Id externe.</param>
    /// <returns>L'élément ou null.</returns>
    public BaseItem? FindByExternalId(string externalId)
    {
        if (string.IsNullOrEmpty(externalId))
        {
            return null;
        }

        return _libraryManager.GetItemList(new InternalItemsQuery
        {
            ChannelIds = new[] { ChannelId },
            ExternalId = externalId,
            IncludeItemTypes = new[] { BaseItemKind.Video },
            Recursive = true,
            Limit = 2,
        }).FirstOrDefault(i => !i.IsFolder && string.Equals(i.ExternalId, externalId, StringComparison.Ordinal));
    }
}
