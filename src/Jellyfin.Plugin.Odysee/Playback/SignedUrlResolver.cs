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

    /// <summary>La sonde de ce claim n'a pas obtenu de 206 direct (mémoire de 10 min) : aucune URL n'est donnée.</summary>
    ProbeFailed,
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
    private readonly ConcurrentDictionary<string, (SignedUrlStatus Status, DateTimeOffset Until)> _negative = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _probeFailed = new(StringComparer.Ordinal);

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
        if (commit && HasProbeFailed(claimId))
        {
            // Revue L7, F1 : sans 206 de la sonde, ni source lisible ni 302.
            return Result(SignedUrlStatus.ProbeFailed, ClaimAccessReason.Allowed);
        }

        var cachedUrl = _urls.TryGetValue(claimId, out var cached) && cached.Until > now;
        if (!cachedUrl)
        {
            _urls.TryRemove(claimId, out _);
            if (_negative.TryGetValue(claimId, out var failed) && failed.Until > now)
            {
                // Revue L7, F2 : un échec récent est resservi sans appel réseau.
                return Result(failed.Status, ClaimAccessReason.Allowed);
            }
        }

        // Le claim est relu s'il a plus de 60 s : la garde financière porte sur l'état courant (ADR-003 §9), y compris
        // quand l'URL vient du cache (revue L7, F3).
        OdyseeClaim? claim;
        try
        {
            claim = await GetFreshClaimAsync(claimId, now, cancellationToken).ConfigureAwait(false);
        }
        catch (OdyseeApiException ex)
        {
            return Failure(ex, claimId, now);
        }

        if (claim is null)
        {
            _urls.TryRemove(claimId, out _);
            return Negative(claimId, SignedUrlStatus.NotFound, ClaimAccessReason.Invalid, now);
        }

        var decision = ClaimAccessGuard.Evaluate(claim, now);
        if (decision.Verified is not { } verified)
        {
            _urls.TryRemove(claimId, out _);
            _metrics?.Increment(PluginCounter.GuardRefusals);
            return Result(decision.IsAccessRestriction ? SignedUrlStatus.GuardRefused : SignedUrlStatus.Unplayable, decision.Reason);
        }

        if (cachedUrl)
        {
            _metrics?.Increment(PluginCounter.RssResolutionsFromCache);
            return new SignedUrlResult(SignedUrlStatus.Ok, cached.Url, cached.SdHash, cached.Size, ClaimAccessReason.Allowed, true, cached.Until);
        }

        if (!_limiter.CanResolve(claimId))
        {
            return Result(_limiter.IsFrozen || _limiter.IsRssCapped ? SignedUrlStatus.RateLimited : SignedUrlStatus.NoBudget, ClaimAccessReason.Allowed);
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

            return Failure(ex, claimId, now);
        }

        _limiter.RecordResolution(claimId);
        if (located is null)
        {
            _logger.LogWarning("Flux Odysee introuvable pour {ClaimId}", claimId);
            return Negative(claimId, SignedUrlStatus.NotFound, ClaimAccessReason.Allowed, now);
        }

        var refusal = await _validator.ValidateAsync(located.Url, cancellationToken).ConfigureAwait(false);
        if (refusal != RedirectRefusal.None)
        {
            _metrics?.Increment(PluginCounter.RedirectTargetsRejected);
            _logger.LogWarning("Cible de redirection Odysee refusée pour {ClaimId} : {Refusal}", claimId, refusal);
            return Negative(claimId, SignedUrlStatus.InvalidTarget, ClaimAccessReason.Allowed, now);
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
        _probeFailed.TryRemove(claimId, out _);
        _negative.TryRemove(claimId, out _);
    }

    /// <summary>
    /// Note qu'une sonde n'a pas obtenu de 206 direct (revue L7, F1) : pendant 10 min, ce claim n'a plus de source
    /// lisible et le point loopback répond 404. L'URL en cache éventuelle est oubliée.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    public void NoteProbeFailure(string claimId)
    {
        var now = _time.GetUtcNow();
        if (_probeFailed.Count > 1024)
        {
            foreach (var stale in _probeFailed.Where(p => p.Value <= now).Select(p => p.Key).ToList())
            {
                _probeFailed.TryRemove(stale, out _);
            }
        }

        _probeFailed[claimId] = now + _limiter.Options.ProbeFailureMemory;
        _urls.TryRemove(claimId, out _);
    }

    /// <summary>Indique si la sonde de ce claim a échoué (sans 206) récemment.</summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>Vrai si la mémoire d'échec est active.</returns>
    public bool HasProbeFailed(string claimId)
        => _probeFailed.TryGetValue(claimId, out var until) && until > _time.GetUtcNow();

    /// <summary>Oublie l'URL signée d'un claim.</summary>
    /// <param name="claimId">Claim.</param>
    public void Invalidate(string claimId) => _urls.TryRemove(claimId, out _);

    private static SignedUrlResult Result(SignedUrlStatus status, ClaimAccessReason reason)
        => new(status, null, null, null, reason, false, null);

    private SignedUrlResult Negative(string claimId, SignedUrlStatus status, ClaimAccessReason reason, DateTimeOffset now)
    {
        if (_negative.Count >= MaxEntries)
        {
            foreach (var stale in _negative.Where(p => p.Value.Until <= now).Select(p => p.Key).ToList())
            {
                _negative.TryRemove(stale, out _);
            }
        }

        if (_negative.Count < MaxEntries)
        {
            _negative[claimId] = (status, now + _limiter.Options.NegativeCacheDuration);
        }

        return Result(status, reason);
    }

    private SignedUrlResult Failure(OdyseeApiException ex, string claimId, DateTimeOffset now)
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
            return Negative(claimId, SignedUrlStatus.InvalidTarget, ClaimAccessReason.Allowed, now);
        }

        _logger.LogWarning("Résolution Odysee en échec : {Kind}", ex.Kind);
        return Negative(claimId, SignedUrlStatus.UpstreamError, ClaimAccessReason.Allowed, now);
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
