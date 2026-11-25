using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Domain;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>Odysee item present in the database (read-only).</summary>
/// <param name="ExternalId">External Id of the item.</param>
/// <param name="ClaimId">Value of <c>ProviderIds["Odysee"]</c> (null if absent).</param>
/// <param name="Scopes">Candidate scopes (private channel); null for an item of the shared v0.1.0 channel.</param>
public sealed record StoredOdyseeItem(string ExternalId, string? ClaimId, IReadOnlyList<string>? Scopes = null);

/// <summary>
/// Census of the Odysee items in the database, for the identity key checks (ADR-002 §1 a). Never modifies
/// the database.
/// </summary>
public interface IOdyseeItemCensus
{
    /// <summary>
    /// Lists the videos of the Odysee channels in the database (private channels and the shared v0.1.0 channel not yet migrated).
    /// </summary>
    /// <param name="limit">Maximum number of items read.</param>
    /// <returns>The items.</returns>
    IReadOnlyList<StoredOdyseeItem> GetStoredItems(int limit);
}

/// <summary>Census through <see cref="ILibraryManager"/>.</summary>
public sealed class LibraryItemCensus : IOdyseeItemCensus
{
    /// <summary>Number of earlier generations accepted for an item of a private channel.</summary>
    public const int GenerationWindow = 16;

    private readonly ILibraryManager _libraryManager;
    private readonly PrivateChannelDirectory _directory;
    private readonly ILogger<LibraryItemCensus> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="LibraryItemCensus"/> class.
    /// </summary>
    /// <param name="libraryManager">Library.</param>
    /// <param name="directory">Private channels.</param>
    /// <param name="logger">Logger.</param>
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
        _logger.LogDebug("Odysee item census: {Count}", items.Count);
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
                // Known generations (drawn at random since the v0.2 review) and, for older stores, the window
                // of the consecutive previous generations.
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
