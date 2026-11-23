// PROTOTYPE phase 0 (cache mémoire de l'hôte), remplacé par FolderCatalog et le cache borné aux lots L4 et L6.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Microsoft.Extensions.Caching.Memory;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Listes du canal (tendances, récents, recherche) construites sur les interfaces étroites d'Odysee : sur-échantillonnage,
/// puis <see cref="ClaimAccessGuard"/> appliquée à CHAQUE claim reçu, puis troncature. Les échecs Odysee
/// (<see cref="OdyseeApiException"/>) remontent : une liste vide ferait purger les éléments existants (ADR-001 §5).
/// </summary>
public sealed class CatalogListing
{
    private const int OverFetchFactor = 3;

    private readonly IOdyseeCatalogApi _catalog;
    private readonly IOdyseeTextSearchApi _textSearch;
    private readonly IMemoryCache _cache;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="CatalogListing"/> class.
    /// </summary>
    /// <param name="catalog">Catalogue Odysee.</param>
    /// <param name="textSearch">Recherche plein texte.</param>
    /// <param name="cache">Cache mémoire.</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    public CatalogListing(IOdyseeCatalogApi catalog, IOdyseeTextSearchApi textSearch, IMemoryCache cache, TimeProvider? timeProvider = null)
    {
        _catalog = catalog;
        _textSearch = textSearch;
        _cache = cache;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>Tendances, gratuites et lisibles uniquement.</summary>
    /// <param name="count">Nombre maximal d'éléments.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les claims gardés.</returns>
    public Task<IReadOnlyList<OdyseeClaim>> GetTrendingAsync(int count, CancellationToken cancellationToken)
        => ListAsync("odysee:trending:" + count.ToString(CultureInfo.InvariantCulture), ClaimOrder.Trending, count, cancellationToken);

    /// <summary>Publications récentes, gratuites et lisibles uniquement.</summary>
    /// <param name="count">Nombre maximal d'éléments.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les claims gardés.</returns>
    public Task<IReadOnlyList<OdyseeClaim>> GetRecentAsync(int count, CancellationToken cancellationToken)
        => ListAsync("odysee:recent:" + count.ToString(CultureInfo.InvariantCulture), ClaimOrder.Recent, count, cancellationToken);

    /// <summary>Recherche lighthouse, hydratation par <c>claim_search</c>, puis garde ; ordre de pertinence conservé.</summary>
    /// <param name="term">Terme (jamais journalisé).</param>
    /// <param name="count">Nombre maximal d'éléments.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les claims gardés.</returns>
    public async Task<IReadOnlyList<OdyseeClaim>> SearchAsync(string term, int count, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(term);
        var key = "odysee:search:" + count.ToString(CultureInfo.InvariantCulture) + ":" + term;
        if (_cache.TryGetValue(key, out IReadOnlyList<OdyseeClaim>? cached) && cached is not null)
        {
            return cached;
        }

        var ids = await _textSearch.SearchAsync(term, 0, count * 2, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<OdyseeClaim> result = Array.Empty<OdyseeClaim>();
        if (ids.Count > 0)
        {
            var query = new ClaimQuery { Order = ClaimOrder.AsRequested, ClaimIds = ids, PageSize = ids.Count, FreeOnly = false };
            var claims = await _catalog.SearchClaimsAsync(query, cancellationToken).ConfigureAwait(false);
            var byId = claims
                .Where(c => c.ClaimId is not null)
                .GroupBy(c => c.ClaimId!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var now = _timeProvider.GetUtcNow();
            result = ids
                .Select(id => byId.GetValueOrDefault(id))
                .Where(c => c is not null && ClaimAccessGuard.Evaluate(c, now).IsAllowed)
                .Select(c => c!)
                .Take(count)
                .ToList();
        }

        _cache.Set(key, result, OdyseeConstants.ResponseCacheDuration);
        return result;
    }

    private async Task<IReadOnlyList<OdyseeClaim>> ListAsync(string key, ClaimOrder order, int count, CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(key, out IReadOnlyList<OdyseeClaim>? cached) && cached is not null)
        {
            return cached;
        }

        var query = new ClaimQuery { Order = order, PageSize = count * OverFetchFactor, FreeOnly = true };
        var claims = await _catalog.SearchClaimsAsync(query, cancellationToken).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        IReadOnlyList<OdyseeClaim> filtered = claims.Where(c => ClaimAccessGuard.Evaluate(c, now).IsAllowed).Take(count).ToList();
        _cache.Set(key, filtered, OdyseeConstants.ResponseCacheDuration);
        return filtered;
    }
}
