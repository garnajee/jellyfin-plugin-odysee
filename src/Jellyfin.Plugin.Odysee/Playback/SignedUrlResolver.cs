using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Playback;

/// <summary>Issue d'une résolution d'URL signée.</summary>
public enum SignedUrlStatus
{
    /// <summary>URL signée obtenue (cache ou résolution).</summary>
    Ok,

    /// <summary>Claim introuvable, ou flux introuvable (404 RSS).</summary>
    NotFound,

    /// <summary>Claim refusé par la garde financière (payant, membres, location, non répertorié, programmé).</summary>
    GuardRefused,

    /// <summary>Claim non lisible (pas une vidéo MP4, données invalides).</summary>
    Unplayable,

    /// <summary>Aucune réservation ni claim engagé : aucune résolution RSS permise (règle de réservation).</summary>
    NoBudget,

    /// <summary>429 d'Odysee ou disjoncteur ouvert : budget gelé.</summary>
    RateLimited,

    /// <summary>Cible de redirection refusée (forme, hôte, DNS non public).</summary>
    InvalidTarget,

    /// <summary>Odysee en erreur.</summary>
    UpstreamError,
}

/// <summary>Résultat d'une résolution. NE JAMAIS JOURNALISER <see cref="Url"/> EN CLAIR.</summary>
/// <param name="Status">Issue.</param>
/// <param name="Url">URL signée (si Ok).</param>
/// <param name="SdHash">Empreinte du fichier (claim frais), si connue.</param>
/// <param name="Size">Taille annoncée par le claim, si connue.</param>
/// <param name="Reason">Raison de la garde.</param>
/// <param name="FromCache">Vrai si l'URL vient du cache.</param>
/// <param name="ExpiresAt">Expiration annoncée (<c>rss_exp</c>), si connue.</param>
public sealed record SignedUrlResult(
    SignedUrlStatus Status,
    Uri? Url,
    string? SdHash,
    long? Size,
    ClaimAccessReason Reason,
    bool FromCache,
    DateTimeOffset? ExpiresAt)
{
    /// <inheritdoc />
    public override string ToString() => "SignedUrlResult(" + Status + ")";
}

/// <summary>
/// Résout l'URL signée d'un claim (ADR-003 §3b, §3c, §8, §9) : claim frais (moins de 60 s) → garde financière →
/// règle de réservation (<see cref="RateLimiter.CanResolve"/>) → voie RSS (<see cref="IOdyseeStreamLocator"/>, un HEAD
/// sans redirection) → validation de la cible (<see cref="RedirectTargetValidator"/>, DNS « toutes adresses publiques »,
/// réserve M1) → cache <c>min(5 min, rss_exp − 90 s)</c> partagé entre utilisateurs.
/// </summary>
public sealed class SignedUrlResolver
{
    /// <summary>Marge avant <c>rss_exp</c>.</summary>
    public static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(90);

    /// <summary>Âge maximal d'un claim utilisé par la garde avant une résolution RSS.</summary>
    public static readonly TimeSpan ClaimFreshness = TimeSpan.FromSeconds(60);

    private const int MaxEntries = 256;

    private readonly IOdyseeCatalogApi _catalog;
    private readonly IOdyseeStreamLocator _locator;
    private readonly RateLimiter _limiter;
    private readonly RedirectTargetValidator _validator;
    private readonly PluginMetrics? _metrics;
    private readonly ILogger<SignedUrlResolver> _logger;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, (Uri Url, DateTimeOffset Until, string? SdHash, long? Size)> _urls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (OdyseeClaim Claim, DateTimeOffset At)> _claims = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="SignedUrlResolver"/> class.
    /// </summary>
    /// <param name="catalog">Catalogue Odysee (claim frais).</param>
    /// <param name="locator">Voie RSS.</param>
    /// <param name="limiter">Budget.</param>
    /// <param name="validator">Validation de la cible.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="metrics">Compteurs (optionnel).</param>
    /// <param name="time">Horloge (null = système).</param>
    public SignedUrlResolver(
        IOdyseeCatalogApi catalog,
        IOdyseeStreamLocator locator,
        RateLimiter limiter,
        RedirectTargetValidator validator,
        ILogger<SignedUrlResolver> logger,
        PluginMetrics? metrics = null,
        TimeProvider? time = null)
    {
        _catalog = catalog;
        _locator = locator;
        _limiter = limiter;
        _validator = validator;
        _logger = logger;
        _metrics = metrics;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Résout l'URL signée.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="commit">Mettre en cache dès la validation (faux pour la sonde : le cache attend un 206, RS-M9).</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Le résultat.</returns>
    public async Task<SignedUrlResult> ResolveAsync(string claimId, bool commit, CancellationToken cancellationToken)
    {
        if (!ClaimAccessGuard.IsClaimId(claimId))
        {
            return Result(SignedUrlStatus.NotFound, ClaimAccessReason.Invalid);
        }

        var now = _time.GetUtcNow();
        if (_urls.TryGetValue(claimId, out var cached))
        {
            if (cached.Until > now)
            {
                _metrics?.Increment(PluginCounter.RssResolutionsFromCache);
                return new SignedUrlResult(SignedUrlStatus.Ok, cached.Url, cached.SdHash, cached.Size, ClaimAccessReason.Allowed, true, cached.Until);
            }

            _urls.TryRemove(claimId, out _);
        }

        // Le claim est relu s'il a plus de 60 s : la garde financière porte sur l'état courant (ADR-003 §9).
        OdyseeClaim? claim;
        try
        {
            claim = await GetFreshClaimAsync(claimId, now, cancellationToken).ConfigureAwait(false);
        }
        catch (OdyseeApiException ex)
        {
            return Failure(ex, now);
        }

        if (claim is null)
        {
            return Result(SignedUrlStatus.NotFound, ClaimAccessReason.Invalid);
        }

        var decision = ClaimAccessGuard.Evaluate(claim, now);
        if (decision.Verified is not { } verified)
        {
            _metrics?.Increment(PluginCounter.GuardRefusals);
            return Result(decision.IsAccessRestriction ? SignedUrlStatus.GuardRefused : SignedUrlStatus.Unplayable, decision.Reason);
        }

        if (!_limiter.CanResolve(claimId))
        {
            return Result(_limiter.IsFrozen ? SignedUrlStatus.RateLimited : SignedUrlStatus.NoBudget, ClaimAccessReason.Allowed);
        }

        SignedStreamUrl? located;
        _logger.LogDebug("Résolution RSS de {ClaimId}", claimId);
        try
        {
            located = await _locator.LocateAsync(verified, cancellationToken).ConfigureAwait(false);
        }
        catch (OdyseeApiException ex)
        {
            if (ex.Kind is not (OdyseeApiErrorKind.CircuitOpen or OdyseeApiErrorKind.Transport or OdyseeApiErrorKind.Timeout))
            {
                // La requête a atteint Odysee : le coût est engagé.
                _limiter.RecordResolution(claimId);
            }

            return Failure(ex, now);
        }

        _limiter.RecordResolution(claimId);
        if (located is null)
        {
            _logger.LogWarning("Flux Odysee introuvable pour {ClaimId}", claimId);
            return Result(SignedUrlStatus.NotFound, ClaimAccessReason.Allowed);
        }

        var refusal = await _validator.ValidateAsync(located.Url, cancellationToken).ConfigureAwait(false);
        if (refusal != RedirectRefusal.None)
        {
            _metrics?.Increment(PluginCounter.RedirectTargetsRejected);
            _logger.LogWarning("Cible de redirection Odysee refusée pour {ClaimId} : {Refusal}", claimId, refusal);
            return Result(SignedUrlStatus.InvalidTarget, ClaimAccessReason.Allowed);
        }

        var until = now + OdyseeConstants.SignedUrlMaxCacheDuration;
        if (located.ExpiresAt is { } exp && exp - ExpiryMargin < until)
        {
            until = exp - ExpiryMargin;
        }

        var size = claim.Value?.Source?.Size;
        var result = new SignedUrlResult(SignedUrlStatus.Ok, located.Url, verified.SdHash, size, ClaimAccessReason.Allowed, false, until);
        if (commit)
        {
            Commit(claimId, result);
        }

        return result;
    }

    /// <summary>
    /// Met en cache une URL signée validée (après le 206 de la sonde, le cas échéant).
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="result">Résultat <see cref="SignedUrlStatus.Ok"/>.</param>
    public void Commit(string claimId, SignedUrlResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.Status != SignedUrlStatus.Ok || result.Url is null || result.FromCache || result.ExpiresAt is not { } until
            || until <= _time.GetUtcNow())
        {
            return;
        }

        if (_urls.Count >= MaxEntries)
        {
            var now = _time.GetUtcNow();
            foreach (var stale in _urls.Where(p => p.Value.Until <= now).Select(p => p.Key).ToList())
            {
                _urls.TryRemove(stale, out _);
            }

            if (_urls.Count >= MaxEntries)
            {
                return;
            }
        }

        _urls[claimId] = (result.Url, until, result.SdHash, result.Size);
    }

    /// <summary>Oublie l'URL signée d'un claim.</summary>
    /// <param name="claimId">Claim.</param>
    public void Invalidate(string claimId) => _urls.TryRemove(claimId, out _);

    private static SignedUrlResult Result(SignedUrlStatus status, ClaimAccessReason reason)
        => new(status, null, null, null, reason, false, null);

    private SignedUrlResult Failure(OdyseeApiException ex, DateTimeOffset now)
    {
        if (ex.Kind == OdyseeApiErrorKind.RateLimited)
        {
            _limiter.Freeze(now + (ex.RetryAfter ?? TimeSpan.FromSeconds(120)));
            _metrics?.Increment(PluginCounter.UpstreamRateLimited);
            return Result(SignedUrlStatus.RateLimited, ClaimAccessReason.Allowed);
        }

        if (ex.Kind == OdyseeApiErrorKind.CircuitOpen)
        {
            return Result(SignedUrlStatus.RateLimited, ClaimAccessReason.Allowed);
        }

        if (ex.Kind == OdyseeApiErrorKind.UntrustedRedirect)
        {
            _metrics?.Increment(PluginCounter.RedirectTargetsRejected);
            return Result(SignedUrlStatus.InvalidTarget, ClaimAccessReason.Allowed);
        }

        _logger.LogWarning("Résolution Odysee en échec : {Kind}", ex.Kind);
        return Result(SignedUrlStatus.UpstreamError, ClaimAccessReason.Allowed);
    }

    private async Task<OdyseeClaim?> GetFreshClaimAsync(string claimId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_claims.TryGetValue(claimId, out var entry) && now - entry.At < ClaimFreshness)
        {
            return entry.Claim;
        }

        var query = new ClaimQuery { Order = ClaimOrder.AsRequested, ClaimIds = [claimId], PageSize = 1, FreeOnly = false };
        var claims = await _catalog.SearchClaimsAsync(query, cancellationToken).ConfigureAwait(false);
        var claim = claims.FirstOrDefault(c => string.Equals(c.ClaimId, claimId, StringComparison.Ordinal));
        if (claim is not null)
        {
            if (_claims.Count >= MaxEntries)
            {
                foreach (var stale in _claims.Where(p => now - p.Value.At >= ClaimFreshness).Select(p => p.Key).ToList())
                {
                    _claims.TryRemove(stale, out _);
                }
            }

            if (_claims.Count < MaxEntries)
            {
                _claims[claimId] = (claim, now);
            }
        }

        return claim;
    }
}
