using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>Claim retained for a folder, with the guard reason.</summary>
/// <param name="Claim">Raw claim.</param>
/// <param name="Reason"><see cref="ClaimAccessReason.Allowed"/> (playable) or a paid, members-only or rental reason (unavailable).</param>
public sealed record CatalogEntry(OdyseeClaim Claim, ClaimAccessReason Reason)
{
    /// <summary>Gets a value indicating whether the claim is playable.</summary>
    public bool IsPlayable => Reason == ClaimAccessReason.Allowed;
}

/// <summary>
/// Content of the channel folders built on Odysee's narrow interfaces: over-sampling, then
/// <see cref="ClaimAccessGuard"/> applied to EVERY claim received, then truncation (ADR-002 §2, §3, §6). Odysee
/// failures (<see cref="OdyseeApiException"/>) bubble up: an empty list would cause existing items to be purged
/// (ADR-001 §5). Cache: the plugin's <see cref="BoundedMemoryCache"/>, never the host cache (ADR-005 §4).
/// </summary>
/// <remarks>
/// "Trending" and "Recent" contain only playable claims (<c>fee_amount "&lt;=0"</c> on the query side);
/// search and retention may also contain paid, members-only or rental claims, shown as
/// unavailable (trade-off A5) if the setting is enabled. No stream call, ever.
/// </remarks>
public sealed class FolderCatalog
{
    /// <summary>Batch size of <c>claim_search</c> with <c>claim_ids</c> (ADR-002 §3 point 3).</summary>
    public const int HydrationBatchSize = 50;

    private const int OverFetchFactor = 3;

    /// <summary>Channels per <c>claim_search channel_ids</c> query (v0.2.0 step B).</summary>
    public const int MaxChannelsPerQuery = 20;

    /// <summary>Hearted channels taken into account at most (sub-folders of « Subscriptions », and channels per merged query).</summary>
    public const int MaxSubscribedChannels = 100;

    /// <summary>Approximate size of a hydrated claim in memory, for cache accounting.</summary>
    private const long ApproximateClaimBytes = 6 * 1024;

    private readonly IOdyseeCatalogApi _catalog;
    private readonly IOdyseeTextSearchApi _textSearch;
    private readonly BoundedMemoryCache _cache;
    private readonly IOdyseeSettings _settings;
    private readonly ThumbnailUrlCache _thumbnails;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="FolderCatalog"/> class.
    /// </summary>
    /// <param name="catalog">Odysee catalog.</param>
    /// <param name="textSearch">Full-text search.</param>
    /// <param name="cache">Plugin's bounded memory cache.</param>
    /// <param name="settings">Settings.</param>
    /// <param name="thumbnails">Known thumbnail URLs (read by the image provider).</param>
    /// <param name="timeProvider">Clock (null = system).</param>
    public FolderCatalog(
        IOdyseeCatalogApi catalog,
        IOdyseeTextSearchApi textSearch,
        BoundedMemoryCache cache,
        IOdyseeSettings settings,
        ThumbnailUrlCache thumbnails,
        TimeProvider? timeProvider = null)
    {
        _catalog = catalog;
        _textSearch = textSearch;
        _cache = cache;
        _settings = settings;
        _thumbnails = thumbnails;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Trending, free and playable only.</summary>
    /// <param name="count">Maximum number of items.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The retained claims.</returns>
    public Task<IReadOnlyList<CatalogEntry>> GetTrendingAsync(int count, CancellationToken cancellationToken)
        => ListAsync("odysee:trending:" + count.ToString(CultureInfo.InvariantCulture), ClaimOrder.Trending, count, cancellationToken);

    /// <summary>Recent publications, free and playable only.</summary>
    /// <param name="count">Maximum number of items.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The retained claims.</returns>
    public Task<IReadOnlyList<CatalogEntry>> GetRecentAsync(int count, CancellationToken cancellationToken)
        => ListAsync("odysee:recent:" + count.ToString(CultureInfo.InvariantCulture), ClaimOrder.Recent, count, cancellationToken);

    /// <summary>
    /// Latest free videos of one or more channels (channel folder, "Subscriptions"; v0.2.0 step B):
    /// <c>claim_search channel_ids</c> in batches of <see cref="MaxChannelsPerQuery"/>, <c>order_by release_time</c>,
    /// <c>fee_amount "&lt;=0"</c>, guard applied to each claim, merged by descending publication date. Bounded
    /// memory cache of 5 min (key: fingerprint of the sorted channels); no stream call and no RSS.
    /// </summary>
    /// <param name="channelIds">claim_id of the channels (the first <see cref="MaxSubscribedChannels"/> in sorted order).</param>
    /// <param name="count">Maximum number of videos.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The retained claims, most recent first.</returns>
    public async Task<IReadOnlyList<CatalogEntry>> GetChannelVideosAsync(IReadOnlyList<string> channelIds, int count, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(channelIds);
        var ids = channelIds.Where(ClaimAccessGuard.IsClaimId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(MaxSubscribedChannels).ToList();
        if (ids.Count == 0 || count <= 0)
        {
            return Array.Empty<CatalogEntry>();
        }

        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(string.Join(',', ids))))[..32];
        var key = "odysee:channels:" + Variant() + ":" + count.ToString(CultureInfo.InvariantCulture) + ":" + digest;
        if (_cache.TryGet(key, out IReadOnlyList<CatalogEntry>? cached) && cached is not null)
        {
            return cached;
        }

        var now = _timeProvider.GetUtcNow();
        var merged = new List<CatalogEntry>();
        foreach (var chunk in ids.Chunk(MaxChannelsPerQuery))
        {
            var query = new ClaimQuery { Order = ClaimOrder.Recent, ChannelIds = chunk, PageSize = Math.Min(count * 2, 100), FreeOnly = true };
            var claims = await _catalog.SearchClaimsAsync(query, cancellationToken).ConfigureAwait(false);
            merged.AddRange(claims.Select(c => Retain(c, now, allowUnavailable: true)).OfType<CatalogEntry>());
        }

        IReadOnlyList<CatalogEntry> result = merged
            .GroupBy(e => e.Claim.ClaimId!, StringComparer.Ordinal)
            .Select(g => g.First())
            .OrderByDescending(e => e.Claim.Value?.ReleaseTime ?? e.Claim.Timestamp ?? 0)
            .ThenBy(e => e.Claim.ClaimId, StringComparer.Ordinal)
            .Take(count)
            .ToList();
        Store(key, result);
        return result;
    }

    /// <summary>
    /// Lighthouse search, hydration by <c>claim_search</c>, then guard; relevance order kept. A 40-hexadecimal
    /// <c>claim_id</c>, an <c>odysee.com</c> URL or <c>lbry://</c> replaces lighthouse
    /// (<c>claim_search claim_ids</c>, <c>resolve</c>). Lighthouse receives <c>nsfw=false</c>; mature content is also
    /// excluded by the guard at hydration.
    /// </summary>
    /// <param name="term">Term (never logged, never in a cache key).</param>
    /// <param name="cacheKey">Fingerprint of the term: the only value entering the cache key.</param>
    /// <param name="count">Maximum number of items.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The retained claims.</returns>
    public async Task<IReadOnlyList<CatalogEntry>> SearchAsync(string term, string cacheKey, int count, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(term);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        var key = "odysee:search:" + Variant() + ":" + count.ToString(CultureInfo.InvariantCulture) + ":" + cacheKey;
        if (_cache.TryGet(key, out IReadOnlyList<CatalogEntry>? cached) && cached is not null)
        {
            return cached;
        }

        IReadOnlyList<CatalogEntry> result;
        var trimmed = term.Trim();
        if (ClaimAccessGuard.IsClaimId(trimmed.ToLowerInvariant()))
        {
            result = (await GetByIdsAsync(new[] { trimmed.ToLowerInvariant() }, cancellationToken).ConfigureAwait(false)).Take(count).ToList();
        }
        else if (TryToLbryUrl(trimmed) is { } lbryUrl)
        {
            var claim = await _catalog.ResolveAsync(lbryUrl, cancellationToken).ConfigureAwait(false);
            result = claim is not null && Retain(claim, _timeProvider.GetUtcNow(), allowUnavailable: true) is { } entry
                ? new[] { entry }
                : Array.Empty<CatalogEntry>();
        }
        else
        {
            var ids = await _textSearch.SearchAsync(term, 0, count * 2, cancellationToken).ConfigureAwait(false);
            result = ids.Count > 0
                ? (await HydrateAsync(ids, cancellationToken).ConfigureAwait(false)).Take(count).ToList()
                : Array.Empty<CatalogEntry>();
        }

        Store(key, result);
        return result;
    }

    /// <summary>Converts an <c>odysee.com</c> or <c>lbry://</c> URL into a <c>lbry://</c> URL (null if the term is not one).</summary>
    /// <param name="term">Term.</param>
    /// <returns>The <c>lbry://</c> URL, or null.</returns>
    internal static string? TryToLbryUrl(string term)
    {
        if (term.StartsWith("lbry://", StringComparison.OrdinalIgnoreCase))
        {
            return term.Length > "lbry://".Length && !term.Any(char.IsWhiteSpace) ? term : null;
        }

        if (!Uri.TryCreate(term, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || !(uri.Host.Equals("odysee.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("www.odysee.com", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var path = Uri.UnescapeDataString(uri.AbsolutePath).Trim('/');
        return path.Length == 0 || path.StartsWith('$') ? null : "lbry://" + path.Replace(':', '#');
    }

    /// <summary>
    /// Hydrates claims by their identifier (retention, ADR-002 §3): batches of 50, never a stream call. Claims
    /// not found or excluded by the guard are omitted; the requested order is kept.
    /// </summary>
    /// <param name="claimIds">Claim identifiers.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The retained claims (playable, or unavailable if the setting allows it).</returns>
    public async Task<IReadOnlyList<CatalogEntry>> GetByIdsAsync(IReadOnlyList<string> claimIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claimIds);
        var ids = claimIds.Where(ClaimAccessGuard.IsClaimId).Distinct(StringComparer.Ordinal).ToList();
        var result = new List<CatalogEntry>(ids.Count);
        foreach (var batch in ids.Chunk(HydrationBatchSize))
        {
            result.AddRange(await HydrateAsync(batch, cancellationToken).ConfigureAwait(false));
        }

        return result;
    }

    private async Task<IReadOnlyList<CatalogEntry>> HydrateAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var query = new ClaimQuery { Order = ClaimOrder.AsRequested, ClaimIds = ids, PageSize = ids.Count, FreeOnly = false };
        var claims = await _catalog.SearchClaimsAsync(query, cancellationToken).ConfigureAwait(false);
        var byId = claims
            .Where(c => c.ClaimId is not null)
            .GroupBy(c => c.ClaimId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var now = _timeProvider.GetUtcNow();
        var entries = new List<CatalogEntry>(ids.Count);
        foreach (var id in ids)
        {
            if (byId.TryGetValue(id, out var claim) && Retain(claim, now, allowUnavailable: true) is { } entry)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    private async Task<IReadOnlyList<CatalogEntry>> ListAsync(string key, ClaimOrder order, int count, CancellationToken cancellationToken)
    {
        if (_cache.TryGet(key, out IReadOnlyList<CatalogEntry>? cached) && cached is not null)
        {
            return cached;
        }

        var query = new ClaimQuery { Order = order, PageSize = count * OverFetchFactor, FreeOnly = true };
        var claims = await _catalog.SearchClaimsAsync(query, cancellationToken).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        IReadOnlyList<CatalogEntry> filtered = claims
            .Select(c => Retain(c, now, allowUnavailable: false))
            .OfType<CatalogEntry>()
            .Take(count)
            .ToList();
        Store(key, filtered);
        return filtered;
    }

    private CatalogEntry? Retain(OdyseeClaim claim, DateTimeOffset now, bool allowUnavailable)
    {
        var decision = ClaimAccessGuard.Evaluate(claim, now);
        var keep = decision.Availability switch
        {
            ClaimAvailability.Playable => true,
            ClaimAvailability.Unavailable => allowUnavailable && _settings.ShowRestrictedAsUnavailable,
            _ => false,
        };
        if (!keep)
        {
            return null;
        }

        if (claim.ClaimId is { } id)
        {
            _thumbnails.Remember(id, claim.Value?.Thumbnail?.Url);
        }

        return new CatalogEntry(claim, decision.Reason);
    }

    private void Store(string key, IReadOnlyList<CatalogEntry> entries)
        => _cache.Set(key, entries, 512 + (entries.Count * ApproximateClaimBytes), OdyseeConstants.ResponseCacheDuration);

    /// <summary>The A5 setting changes the content of the lists: it enters the cache key.</summary>
    private string Variant() => _settings.ShowRestrictedAsUnavailable ? "u" : "p";
}
