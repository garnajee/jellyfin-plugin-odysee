// PROTOTYPE phase 0
// Voie RSS : HEAD sur https://odysee.com/$/rss/media/{name}/{claimId}/{sd6}.mp4 SANS suivre la redirection,
// lecture du Location signé (player.odycdn.com, rss_exp ≈ +600 s). Testé le 2026-11-19 (api-inventory §4.3).
using System;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Odysee.Http;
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
/// Implémentation : claim frais → garde → URL RSS → HEAD sans redirection → validation → cache ≤ 5 min.
/// </summary>
public sealed class OdyseeStreamResolver : IOdyseeStreamResolver
{
    /// <summary>Âge maximal du claim utilisé avant de construire l'URL RSS (garde financière).</summary>
    internal static readonly TimeSpan ClaimMaxAgeForPlayback = TimeSpan.FromSeconds(60);

    /// <summary>Marge de sécurité avant <c>rss_exp</c>.</summary>
    internal static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(90);

    private readonly IOdyseeClient _client;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<OdyseeStreamResolver> _logger;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeStreamResolver"/> class.
    /// </summary>
    /// <param name="client">Client Odysee.</param>
    /// <param name="httpClientFactory">Fabrique HTTP.</param>
    /// <param name="cache">Cache mémoire.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    public OdyseeStreamResolver(IOdyseeClient client, IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<OdyseeStreamResolver> logger, TimeProvider? timeProvider = null)
    {
        _client = client;
        _httpClientFactory = httpClientFactory;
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

        OdyseeClaim? claim;
        try
        {
            claim = await _client.GetClaimByIdAsync(claimId, ClaimMaxAgeForPlayback, cancellationToken).ConfigureAwait(false);
        }
        catch (OdyseeApiException ex)
        {
            _logger.LogWarning(ex, "Résolution du claim {ClaimId} impossible", claimId);
            return new(StreamResolveStatus.UpstreamError, null, ClaimAccessReason.Invalid);
        }

        if (claim is null)
        {
            return new(StreamResolveStatus.NotFound, null, ClaimAccessReason.Invalid);
        }

        // GARDE FINANCIÈRE : avant toute construction d'URL RSS (le serveur d'Odysee appelle get, qui peut acheter).
        var decision = ClaimAccessGuard.Evaluate(claim, _timeProvider.GetUtcNow());
        if (!decision.IsAllowed)
        {
            return new(decision.IsAccessRestriction ? StreamResolveStatus.Forbidden : StreamResolveStatus.Unplayable, null, decision.Reason);
        }

        var rssUrl = OdyseeUrls.BuildRssMediaUrl(claim.Name!, claim.ClaimId!, claim.Value!.Source!.SdHash!);

        Uri? location;
        try
        {
            var http = _httpClientFactory.CreateClient(OdyseeConstants.HttpClientNoRedirectName);
            using var request = new HttpRequestMessage(HttpMethod.Head, rssUrl);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // Observé pour les claims protégés (api-inventory §4.3) ; ici le claim a passé la garde.
                _logger.LogWarning("RSS media 404 pour {ClaimId}", claimId);
                return new(StreamResolveStatus.NotFound, null, ClaimAccessReason.Allowed);
            }

            if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.MovedPermanently or HttpStatusCode.PermanentRedirect))
            {
                _logger.LogWarning("RSS media : statut inattendu {Status} pour {ClaimId}", (int)response.StatusCode, claimId);
                return new(StreamResolveStatus.UpstreamError, null, ClaimAccessReason.Allowed);
            }

            location = response.Headers.Location;
            if (location is not null && !location.IsAbsoluteUri)
            {
                location = new Uri(rssUrl, location);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "RSS media injoignable pour {ClaimId}", claimId);
            return new(StreamResolveStatus.UpstreamError, null, ClaimAccessReason.Allowed);
        }

        if (!OdyseeUrls.TryValidateSignedRedirect(location, out var signed) || signed is null)
        {
            _logger.LogWarning("Redirection refusée (hôte ou schéma hors liste blanche) : {Location}", OdyseeUrls.Mask(location));
            return new(StreamResolveStatus.UpstreamError, null, ClaimAccessReason.Allowed);
        }

        var now = _timeProvider.GetUtcNow();
        var expiry = now + OdyseeConstants.SignedUrlMaxCacheDuration;
        var rssExp = OdyseeUrls.ReadRssExpiry(signed);
        if (rssExp is not null && rssExp.Value - ExpiryMargin < expiry)
        {
            expiry = rssExp.Value - ExpiryMargin;
        }

        if (expiry > now)
        {
            _cache.Set(cacheKey, signed, expiry);
        }

        _logger.LogDebug(
            "URL signée obtenue pour {ClaimId} : {Url} (cache jusqu'à {Expiry})",
            claimId,
            OdyseeUrls.Mask(signed),
            expiry.ToString("O", CultureInfo.InvariantCulture));
        return new(StreamResolveStatus.Ok, signed, ClaimAccessReason.Allowed);
    }
}
