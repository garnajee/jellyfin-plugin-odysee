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

/// <summary>Chaîne Odysee retenue par la garde (titre BRUT : nettoyé par le registre et le constructeur d'éléments).</summary>
/// <param name="ClaimId">claim_id de la chaîne.</param>
/// <param name="RawTitle">Titre ou nom <c>@…</c> brut.</param>
public sealed record ChannelCandidate(string ClaimId, string? RawTitle);

/// <summary>
/// Recherche de CHAÎNES (v0.2.0 étape B) : lighthouse <c>claimType=channel</c>, hydratation par <c>claim_search
/// claim_ids</c> (api-inventory §2.2, testé le 2026-11-24 : <c>value_type "channel"</c>, <c>value.title</c>,
/// <c>value.thumbnail.url</c>, <c>value.tags</c>), puis <see cref="ClaimAccessGuard.IsListableChannel"/> sur CHAQUE
/// claim reçu. Cache mémoire borné par empreinte du terme (jamais le terme).
/// </summary>
public sealed class ChannelCatalog
{
    /// <summary>Chaînes au plus par recherche.</summary>
    public const int MaxChannelsPerSearch = 10;

    private readonly IOdyseeCatalogApi _catalog;
    private readonly IOdyseeChannelSearchApi _search;
    private readonly BoundedMemoryCache _cache;
    private readonly ThumbnailUrlCache _thumbnails;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelCatalog"/> class.
    /// </summary>
    /// <param name="catalog">Catalogue Odysee (hydratation).</param>
    /// <param name="search">Recherche de chaînes.</param>
    /// <param name="cache">Cache mémoire borné.</param>
    /// <param name="thumbnails">URL de miniatures connues.</param>
    public ChannelCatalog(IOdyseeCatalogApi catalog, IOdyseeChannelSearchApi search, BoundedMemoryCache cache, ThumbnailUrlCache thumbnails)
    {
        _catalog = catalog;
        _search = search;
        _cache = cache;
        _thumbnails = thumbnails;
    }

    /// <summary>
    /// Mémorise les miniatures des chaînes signataires de vidéos listées (évite un <c>claim_search</c> par dossier de
    /// chaîne au rafraîchissement des images).
    /// </summary>
    /// <param name="entries">Entrées listées.</param>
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
    /// Recherche des chaînes par terme.
    /// </summary>
    /// <param name="term">Terme (jamais journalisé, jamais dans une clé de cache).</param>
    /// <param name="cacheKey">Empreinte du terme.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les chaînes retenues, dans l'ordre de pertinence.</returns>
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
