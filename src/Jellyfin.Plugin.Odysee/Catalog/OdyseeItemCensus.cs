using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>Élément Odysee présent en base (lecture seule).</summary>
/// <param name="ExternalId">Id externe de l'élément.</param>
/// <param name="ClaimId">Valeur de <c>ProviderIds["Odysee"]</c> (null si absente).</param>
public sealed record StoredOdyseeItem(string ExternalId, string? ClaimId);

/// <summary>
/// Recensement des éléments Odysee en base, pour les contrôles de la clé d'identité (ADR-002 §1 a). Ne modifie jamais
/// la base.
/// </summary>
public interface IOdyseeItemCensus
{
    /// <summary>
    /// Liste des vidéos du canal Odysee en base (tous dossiers, y compris les dossiers sans parent).
    /// </summary>
    /// <param name="limit">Nombre maximal d'éléments lus.</param>
    /// <returns>Les éléments.</returns>
    IReadOnlyList<StoredOdyseeItem> GetStoredItems(int limit);
}

/// <summary>Recensement par <see cref="ILibraryManager"/>.</summary>
public sealed class LibraryItemCensus : IOdyseeItemCensus
{
    private readonly ILibraryManager _libraryManager;
    private readonly OdyseeItemLookup _lookup;
    private readonly ILogger<LibraryItemCensus> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryItemCensus"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="lookup">Recherche d'éléments Odysee (Id du canal).</param>
    /// <param name="logger">Journal.</param>
    public LibraryItemCensus(ILibraryManager libraryManager, OdyseeItemLookup lookup, ILogger<LibraryItemCensus> logger)
    {
        _libraryManager = libraryManager;
        _lookup = lookup;
        _logger = logger;
    }

    /// <inheritdoc />
    public IReadOnlyList<StoredOdyseeItem> GetStoredItems(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            ChannelIds = new[] { _lookup.ChannelId },
            IncludeItemTypes = new[] { BaseItemKind.Video },
            Recursive = true,
            Limit = limit,
        });
        _logger.LogDebug("Recensement des éléments Odysee : {Count}", items.Count);
        return items
            .Where(i => !i.IsFolder && !string.IsNullOrEmpty(i.ExternalId))
            .Select(i => new StoredOdyseeItem(i.ExternalId, i.ProviderIds.GetValueOrDefault(ClaimMapper.ProviderKey)))
            .ToList();
    }
}
