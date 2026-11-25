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

/// <summary>Claim retenu pour un dossier, avec la raison de la garde.</summary>
/// <param name="Claim">Claim brut.</param>
/// <param name="Reason"><see cref="ClaimAccessReason.Allowed"/> (lisible) ou une raison payante, membres, location (indisponible).</param>
public sealed record CatalogEntry(OdyseeClaim Claim, ClaimAccessReason Reason)
{
    /// <summary>Gets a value indicating whether le claim est lisible.</summary>
    public bool IsPlayable => Reason == ClaimAccessReason.Allowed;
}

/// <summary>
/// Contenu des dossiers du canal construit sur les interfaces étroites d'Odysee : sur-échantillonnage, puis
/// <see cref="ClaimAccessGuard"/> appliquée à CHAQUE claim reçu, puis troncature (ADR-002 §2, §3, §6). Les échecs
/// Odysee (<see cref="OdyseeApiException"/>) remontent : une liste vide ferait purger les éléments existants
/// (ADR-001 §5). Cache : <see cref="BoundedMemoryCache"/> du plugin, jamais le cache de l'hôte (ADR-005 §4).
/// </summary>
/// <remarks>
/// « Tendances » et « Récents » ne contiennent que des claims lisibles (<c>fee_amount "&lt;=0"</c> côté requête) ;
/// la recherche et la conservation peuvent aussi contenir des claims payants, membres ou en location, affichés comme
/// indisponibles (arbitrage A5) si le réglage est actif. Aucun appel de flux, jamais.
/// </remarks>
public sealed class FolderCatalog
{
    /// <summary>Taille de lot de <c>claim_search</c> avec <c>claim_ids</c> (ADR-002 §3 point 3).</summary>
    public const int HydrationBatchSize = 50;

    private const int OverFetchFactor = 3;

    /// <summary>Chaînes par requête <c>claim_search channel_ids</c> (v0.2.0 étape B).</summary>
    public const int MaxChannelsPerQuery = 20;

    /// <summary>Chaînes favorites prises en compte au plus pour « Abonnements » (5 requêtes au plus).</summary>
    public const int MaxSubscribedChannels = 100;

    /// <summary>Vidéos au plus dans « Abonnements ».</summary>
    public const int SubscriptionItemCount = 50;

    /// <summary>Taille approximative d'un claim hydraté en mémoire, pour la comptabilité du cache.</summary>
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
    /// <param name="catalog">Catalogue Odysee.</param>
    /// <param name="textSearch">Recherche plein texte.</param>
    /// <param name="cache">Cache mémoire borné du plugin.</param>
    /// <param name="settings">Réglages.</param>
    /// <param name="thumbnails">URL de miniatures connues (lues par le fournisseur d'images).</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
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

    /// <summary>Tendances, gratuites et lisibles uniquement.</summary>
    /// <param name="count">Nombre maximal d'éléments.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les claims gardés.</returns>
    public Task<IReadOnlyList<CatalogEntry>> GetTrendingAsync(int count, CancellationToken cancellationToken)
        => ListAsync("odysee:trending:" + count.ToString(CultureInfo.InvariantCulture), ClaimOrder.Trending, count, cancellationToken);

    /// <summary>Publications récentes, gratuites et lisibles uniquement.</summary>
    /// <param name="count">Nombre maximal d'éléments.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les claims gardés.</returns>
    public Task<IReadOnlyList<CatalogEntry>> GetRecentAsync(int count, CancellationToken cancellationToken)
        => ListAsync("odysee:recent:" + count.ToString(CultureInfo.InvariantCulture), ClaimOrder.Recent, count, cancellationToken);

    /// <summary>
    /// Dernières vidéos gratuites d'une ou plusieurs chaînes (dossier d'une chaîne, « Abonnements » ; v0.2.0 étape B) :
    /// <c>claim_search channel_ids</c> par lots de <see cref="MaxChannelsPerQuery"/>, <c>order_by release_time</c>,
    /// <c>fee_amount "&lt;=0"</c>, garde appliquée à chaque claim, fusion par date de publication décroissante. Cache
    /// mémoire borné de 5 min (clé : empreinte des chaînes triées) ; aucun appel de flux ni RSS.
    /// </summary>
    /// <param name="channelIds">claim_id des chaînes (les <see cref="MaxSubscribedChannels"/> premiers dans l'ordre trié).</param>
    /// <param name="count">Nombre maximal de vidéos.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les claims gardés, le plus récent d'abord.</returns>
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
    /// Recherche lighthouse, hydratation par <c>claim_search</c>, puis garde ; ordre de pertinence conservé. Un
    /// <c>claim_id</c> de 40 hexadécimaux, une URL <c>odysee.com</c> ou <c>lbry://</c> remplace lighthouse
    /// (<c>claim_search claim_ids</c>, <c>resolve</c>). Lighthouse reçoit <c>nsfw=false</c> ; les matures sont de plus
    /// exclus par la garde à l'hydratation.
    /// </summary>
    /// <param name="term">Terme (jamais journalisé, jamais dans une clé de cache).</param>
    /// <param name="cacheKey">Empreinte du terme : seule valeur entrant dans la clé du cache.</param>
    /// <param name="count">Nombre maximal d'éléments.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les claims gardés.</returns>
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

    /// <summary>Convertit une URL <c>odysee.com</c> ou <c>lbry://</c> en URL <c>lbry://</c> (null si le terme n'en est pas une).</summary>
    /// <param name="term">Terme.</param>
    /// <returns>L'URL <c>lbry://</c>, ou null.</returns>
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
    /// Hydrate des claims par leur identifiant (conservation, ADR-002 §3) : lots de 50, jamais d'appel de flux. Les claims
    /// introuvables ou exclus par la garde sont omis ; l'ordre demandé est conservé.
    /// </summary>
    /// <param name="claimIds">Identifiants de claims.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les claims retenus (lisibles, ou indisponibles si le réglage l'autorise).</returns>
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

    /// <summary>Le réglage A5 change le contenu des listes : il entre dans la clé de cache.</summary>
    private string Variant() => _settings.ShowRestrictedAsUnavailable ? "u" : "p";
}
