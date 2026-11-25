using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Domain;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>Élément Odysee présent en base (lecture seule).</summary>
/// <param name="ExternalId">Id externe de l'élément.</param>
/// <param name="ClaimId">Valeur de <c>ProviderIds["Odysee"]</c> (null si absente).</param>
/// <param name="Scopes">Portées candidates (canal privé) ; null pour un élément du canal partagé de v0.1.0.</param>
public sealed record StoredOdyseeItem(string ExternalId, string? ClaimId, IReadOnlyList<string>? Scopes = null);

/// <summary>
/// Recensement des éléments Odysee en base, pour les contrôles de la clé d'identité (ADR-002 §1 a). Ne modifie jamais
/// la base.
/// </summary>
public interface IOdyseeItemCensus
{
    /// <summary>
    /// Liste des vidéos des canaux Odysee en base (canaux privés et canal partagé de v0.1.0 pas encore migré).
    /// </summary>
    /// <param name="limit">Nombre maximal d'éléments lus.</param>
    /// <returns>Les éléments.</returns>
    IReadOnlyList<StoredOdyseeItem> GetStoredItems(int limit);
}

/// <summary>Recensement par <see cref="ILibraryManager"/>.</summary>
public sealed class LibraryItemCensus : IOdyseeItemCensus
{
    /// <summary>Nombre de générations antérieures acceptées pour un élément d'un canal privé.</summary>
    public const int GenerationWindow = 16;

    private readonly ILibraryManager _libraryManager;
    private readonly PrivateChannelDirectory _directory;
    private readonly ILogger<LibraryItemCensus> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryItemCensus"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="directory">Canaux privés.</param>
    /// <param name="logger">Journal.</param>
    public LibraryItemCensus(ILibraryManager libraryManager, PrivateChannelDirectory directory, ILogger<LibraryItemCensus> logger)
    {
        _libraryManager = libraryManager;
        _directory = directory;
        _logger = logger;
    }

    /// <inheritdoc />
    public IReadOnlyList<StoredOdyseeItem> GetStoredItems(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var channels = _directory.ChannelIds.Append(_directory.LegacyChannelId).ToArray();
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            ChannelIds = channels,
            IncludeItemTypes = new[] { BaseItemKind.Video },
            Recursive = true,
            Limit = limit,
        });
        _logger.LogDebug("Recensement des éléments Odysee : {Count}", items.Count);
        var result = new List<StoredOdyseeItem>(items.Count);
        foreach (var item in items.Where(i => !i.IsFolder && !string.IsNullOrEmpty(i.ExternalId)))
        {
            var claimId = item.ProviderIds.GetValueOrDefault(ClaimMapper.ProviderKey);
            if (item.ChannelId == _directory.LegacyChannelId)
            {
                result.Add(new StoredOdyseeItem(item.ExternalId, claimId));
            }
            else if (_directory.SlotOfChannel(item.ChannelId) is { } slot && _directory.Slots.Generation(slot) is var generation and > 0)
            {
                // Générations connues (tirées au hasard depuis la revue v0.2) et, pour les magasins plus anciens, la fenêtre
                // des générations consécutives précédentes.
                var scopes = _directory.Slots.KnownGenerations(slot)
                    .Concat(Enumerable.Range(Math.Max(1, generation - GenerationWindow + 1), Math.Min(generation, GenerationWindow)))
                    .Distinct()
                    .Select(g => ItemIdentity.SlotScope(slot, g))
                    .ToList();
                result.Add(new StoredOdyseeItem(item.ExternalId, claimId, scopes));
            }
        }

        return result;
    }
}
