// PROTOTYPE phase 0 (remplacé par SignedUrlResolver au lot L7). La voie RSS vit dans IOdyseeStreamLocator.
using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>Issue de la résolution d'une URL de lecture.</summary>
public enum StreamResolveStatus
{
    /// <summary>URL signée obtenue.</summary>
    Ok,

    /// <summary>Claim introuvable.</summary>
    NotFound,

    /// <summary>Claim refusé par la garde (payant, membres…).</summary>
    Forbidden,

    /// <summary>Claim non lisible (pas un MP4 vidéo).</summary>
    Unplayable,

    /// <summary>Odysee a échoué ou a répondu de façon inattendue.</summary>
    UpstreamError,
}

/// <summary>Résultat de résolution.</summary>
/// <param name="Status">Statut.</param>
/// <param name="SignedUrl">URL signée (si Ok). NE JAMAIS JOURNALISER EN CLAIR.</param>
/// <param name="Reason">Raison de la garde.</param>
public sealed record StreamResolveResult(StreamResolveStatus Status, Uri? SignedUrl, ClaimAccessReason Reason);

/// <summary>Résout l'URL signée d'un claim, garde comprise.</summary>
public interface IOdyseeStreamResolver
{
    /// <summary>Résout l'URL de lecture fraîche d'un claim.</summary>
    /// <param name="claimId">Identifiant.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Le résultat.</returns>
    Task<StreamResolveResult> ResolveAsync(string claimId, CancellationToken cancellationToken);
}

/// <summary>
/// Implémentation : claim frais → garde → localisateur de flux (HEAD sans redirection, cible validée) → cache ≤ 5 min.
/// </summary>
public sealed class OdyseeStreamResolver : IOdyseeStreamResolver
{
    /// <summary>Marge de sécurité avant <c>rss_exp</c>.</summary>
    internal static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(90);

    private readonly IOdyseeCatalogApi _catalog;
    private readonly IOdyseeStreamLocator _locator;
    private readonly IMemoryCache _cache;
    private readonly ILogger<OdyseeStreamResolver> _logger;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeStreamResolver"/> class.
    /// </summary>
    /// <param name="catalog">Catalogue Odysee.</param>
    /// <param name="locator">Localisateur de flux.</param>
    /// <param name="cache">Cache mémoire.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    public OdyseeStreamResolver(IOdyseeCatalogApi catalog, IOdyseeStreamLocator locator, IMemoryCache cache, ILogger<OdyseeStreamResolver> logger, TimeProvider? timeProvider = null)
    {
        _catalog = catalog;
        _locator = locator;
        _cache = cache;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<StreamResolveResult> ResolveAsync(string claimId, CancellationToken cancellationToken)
    {
        if (!ClaimAccessGuard.IsClaimId(claimId))
        {
            return new(StreamResolveStatus.NotFound, null, ClaimAccessReason.Invalid);
        }

        var cacheKey = "odysee:signed:" + claimId;
        if (_cache.TryGetValue(cacheKey, out Uri? cachedUrl) && cachedUrl is not null)
        {
            return new(StreamResolveStatus.Ok, cachedUrl, ClaimAccessReason.Allowed);
        }

        // Claim TOUJOURS frais (jamais en cache) : la garde financière s'applique à l'état courant (ADR-003 §9).
        OdyseeClaim? claim;
        try
        {
            var query = new ClaimQuery { Order = ClaimOrder.AsRequested, ClaimIds = [claimId], PageSize = 1, FreeOnly = false };
            var claims = await _catalog.SearchClaimsAsync(query, cancellationToken).ConfigureAwait(false);
            claim = claims.FirstOrDefault(c => string.Equals(c.ClaimId, claimId, StringComparison.Ordinal));
        }
        catch (OdyseeApiException ex)
        {
            _logger.LogWarning("Résolution du claim {ClaimId} impossible : {Kind}", claimId, ex.Kind);
            return new(StreamResolveStatus.UpstreamError, null, ClaimAccessReason.Invalid);
        }

        if (claim is null)
        {
            return new(StreamResolveStatus.NotFound, null, ClaimAccessReason.Invalid);
        }

        // GARDE FINANCIÈRE : avant tout appel de flux (le serveur d'Odysee appelle get, qui peut acheter).
        var decision = ClaimAccessGuard.Evaluate(claim, _timeProvider.GetUtcNow());
        if (decision.Verified is not { } verified)
        {
            return new(decision.IsAccessRestriction ? StreamResolveStatus.Forbidden : StreamResolveStatus.Unplayable, null, decision.Reason);
        }

        SignedStreamUrl? located;
        try
        {
            located = await _locator.LocateAsync(verified, cancellationToken).ConfigureAwait(false);
        }
        catch (OdyseeApiException ex)
        {
            _logger.LogWarning("Localisation du flux de {ClaimId} impossible : {Kind}", claimId, ex.Kind);
            return new(StreamResolveStatus.UpstreamError, null, ClaimAccessReason.Allowed);
        }

        if (located is null)
        {
            // 404 observé pour les claims protégés (api-inventory §4.3) ; ici le claim a passé la garde.
            _logger.LogWarning("Flux introuvable pour {ClaimId}", claimId);
            return new(StreamResolveStatus.NotFound, null, ClaimAccessReason.Allowed);
        }

        // Seule une cible validée (donc un appel réussi) est mise en cache : jamais un 3xx refusé.
        var signed = located.Url;
        var now = _timeProvider.GetUtcNow();
        var expiry = now + OdyseeConstants.SignedUrlMaxCacheDuration;
        if (located.ExpiresAt is { } rssExp && rssExp > DateTimeOffset.MinValue + ExpiryMargin && rssExp - ExpiryMargin < expiry)
        {
            expiry = rssExp - ExpiryMargin;
        }

        if (expiry > now)
        {
            _cache.Set(cacheKey, signed, expiry);
        }

        _logger.LogDebug(
            "URL signée obtenue pour {ClaimId} : {Url} (cache jusqu'à {Expiry})",
            claimId,
            LogRedactor.RedactUrl(signed),
            expiry.ToString("O", CultureInfo.InvariantCulture));
        return new(StreamResolveStatus.Ok, signed, ClaimAccessReason.Allowed);
    }
}
