using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>Odysee channel retained by the guard (RAW title: cleaned by the registry and the item builder).</summary>
/// <param name="ClaimId">claim_id of the channel.</param>
/// <param name="RawTitle">Raw title or <c>@...</c> name.</param>
public sealed record ChannelCandidate(string ClaimId, string? RawTitle);

/// <summary>
/// CHANNEL search (v0.2.0 step B): lighthouse <c>claimType=channel</c>, hydration by <c>claim_search
/// claim_ids</c> (api-inventory §2.2, tested on 2026-11-24: <c>value_type "channel"</c>, <c>value.title</c>,
/// <c>value.thumbnail.url</c>, <c>value.tags</c>), then <see cref="ClaimAccessGuard.IsListableChannel"/> on EVERY
/// claim received. Bounded memory cache keyed by the term fingerprint (never the term).
/// </summary>
public sealed class ChannelCatalog
{
    /// <summary>Maximum number of channels per search.</summary>
    public const int MaxChannelsPerSearch = 10;

    private readonly IOdyseeCatalogApi _catalog;
    private readonly IOdyseeChannelSearchApi _search;
    private readonly BoundedMemoryCache _cache;
    private readonly ThumbnailUrlCache _thumbnails;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelCatalog"/> class.
    /// </summary>
    /// <param name="catalog">Odysee catalog (hydration).</param>
    /// <param name="search">Channel search.</param>
    /// <param name="cache">Bounded memory cache.</param>
    /// <param name="thumbnails">Known thumbnail URLs.</param>
    public ChannelCatalog(IOdyseeCatalogApi catalog, IOdyseeChannelSearchApi search, BoundedMemoryCache cache, ThumbnailUrlCache thumbnails)
    {
        _catalog = catalog;
        _search = search;
        _cache = cache;
        _thumbnails = thumbnails;
    }

    /// <summary>
    /// Remembers the thumbnails of the signing channels of listed videos (avoids one <c>claim_search</c> per channel
    /// folder when refreshing images).
    /// </summary>
    /// <param name="entries">Listed entries.</param>
    public void RememberSigningThumbnails(IEnumerable<CatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        foreach (var channel in entries.Select(e => e.Claim.SigningChannel).OfType<SigningChannel>())
        {
            if (ClaimAccessGuard.IsClaimId(channel.ClaimId))
            {
                _thumbnails.Remember(channel.ClaimId!, channel.Value?.Thumbnail?.Url);
            }
        }
    }

    /// <summary>
    /// Searches channels by term.
    /// </summary>
    /// <param name="term">Term (never logged, never in a cache key).</param>
    /// <param name="cacheKey">Fingerprint of the term.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The retained channels, in relevance order.</returns>
    public async Task<IReadOnlyList<ChannelCandidate>> SearchAsync(string term, string cacheKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(term);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        var key = "odysee:channel-search:" + MaxChannelsPerSearch.ToString(CultureInfo.InvariantCulture) + ":" + cacheKey;
        if (_cache.TryGet(key, out IReadOnlyList<ChannelCandidate>? cached) && cached is not null)
        {
            return cached;
        }

        var ids = await _search.SearchChannelsAsync(term, 0, MaxChannelsPerSearch * 2, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ChannelCandidate> result = ids.Count > 0
            ? (await HydrateAsync(ids, cancellationToken).ConfigureAwait(false)).Take(MaxChannelsPerSearch).ToList()
            : Array.Empty<ChannelCandidate>();
        _cache.Set(key, result, 256 + (result.Count * 512L), OdyseeConstants.ResponseCacheDuration);
        return result;
    }

    private async Task<IReadOnlyList<ChannelCandidate>> HydrateAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var requested = ids.Where(ClaimAccessGuard.IsClaimId).Distinct(StringComparer.Ordinal).Take(FolderCatalog.HydrationBatchSize).ToList();
        if (requested.Count == 0)
        {
            return Array.Empty<ChannelCandidate>();
        }

        var query = new ClaimQuery { Order = ClaimOrder.AsRequested, ClaimIds = requested, PageSize = requested.Count, FreeOnly = false };
        var claims = await _catalog.SearchClaimsAsync(query, cancellationToken).ConfigureAwait(false);
        var byId = claims
            .Where(c => c.ClaimId is not null)
            .GroupBy(c => c.ClaimId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var result = new List<ChannelCandidate>(requested.Count);
        foreach (var id in requested)
        {
            if (byId.TryGetValue(id, out var claim) && ClaimAccessGuard.IsListableChannel(claim))
            {
                _thumbnails.Remember(id, claim.Value?.Thumbnail?.Url);
                result.Add(new ChannelCandidate(id, string.IsNullOrWhiteSpace(claim.Value?.Title) ? claim.Name : claim.Value!.Title));
            }
        }

        return result;
    }
}
