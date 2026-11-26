using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Domain;
using MediaBrowser.Controller.Channels;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Turns the retained claims of a folder into channel items: playable (dynamic source supplied at playback time,
/// ADR-003 §2) or shown as unavailable (no source, never a stream call; trade-off A5).
/// </summary>
public sealed class CatalogItemMapper
{
    private readonly IItemIdentityProvider _identity;
    private readonly IOdyseeSettings _settings;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatalogItemMapper"/> class.
    /// </summary>
    /// <param name="identity">Item identity (external Ids with a secret key).</param>
    /// <param name="settings">Settings.</param>
    /// <param name="timeProvider">Clock (null = system).</param>
    public CatalogItemMapper(IItemIdentityProvider identity, IOdyseeSettings settings, TimeProvider? timeProvider = null)
    {
        _identity = identity;
        _settings = settings;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Gets a value indicating whether <c>Studios</c> receives the channel title. False until L0.12 (Studio entities
    /// created by the host, anonymous <c>/Studios/{name}/Images</c> route) is verified in a container (plan, L0.12).
    /// </summary>
    internal static bool PopulateStudios => false;

    /// <summary>
    /// Converts the entries of a folder; the guard is re-evaluated for each claim (defense in depth).
    /// </summary>
    /// <param name="entries">Entries retained by <see cref="FolderCatalog"/>.</param>
    /// <returns>The channel items.</returns>
    public List<ChannelItemInfo> Map(IReadOnlyList<CatalogEntry> entries)
        => Map(entries, _identity.GetItemExternalId);

    /// <summary>
    /// Converts the entries of a private channel folder: external Ids of the slot scope.
    /// </summary>
    /// <param name="entries">Retained entries.</param>
    /// <param name="scope">Slot scope (<see cref="ItemIdentity.SlotScope"/>).</param>
    /// <returns>The channel items.</returns>
    public List<ChannelItemInfo> Map(IReadOnlyList<CatalogEntry> entries, string scope)
    {
        ArgumentException.ThrowIfNullOrEmpty(scope);
        return Map(entries, claimId => _identity.GetSlotItemExternalId(scope, claimId));
    }

    private List<ChannelItemInfo> Map(IReadOnlyList<CatalogEntry> entries, Func<string, string> externalId)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var now = _timeProvider.GetUtcNow();
        var items = new List<ChannelItemInfo>(entries.Count);

        foreach (var entry in entries)
        {
            // The reason carried by the entry is not taken on trust.
            var decision = ClaimAccessGuard.Evaluate(entry.Claim, now);
            var claimId = entry.Claim.ClaimId!;
            switch (decision.Availability)
            {
                case ClaimAvailability.Playable:
                    items.Add(ClaimMapper.ToChannelItem(
                        entry.Claim,
                        externalId(claimId),
                        includeStudios: PopulateStudios,
                        language: _settings.Language));
                    break;
                case ClaimAvailability.Unavailable when _settings.ShowRestrictedAsUnavailable:
                    items.Add(ClaimMapper.ToChannelItem(
                        entry.Claim,
                        externalId(claimId),
                        decision.Reason,
                        PopulateStudios,
                        _settings.Language));
                    break;
                default:
                    break;
            }
        }

        return items;
    }
}
