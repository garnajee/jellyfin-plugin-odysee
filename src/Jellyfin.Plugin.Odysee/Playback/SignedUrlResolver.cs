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

/// <summary>Outcome of a signed URL resolution.</summary>
public enum SignedUrlStatus
{
    /// <summary>Signed URL obtained (cache or resolution).</summary>
    Ok,

    /// <summary>Claim not found, or stream not found (RSS 404).</summary>
    NotFound,

    /// <summary>Claim refused by the financial guard (paid, members, rental, unlisted, scheduled).</summary>
    GuardRefused,

    /// <summary>Claim not playable (not an MP4 video, invalid data).</summary>
    Unplayable,

    /// <summary>No reservation nor committed claim: no RSS resolution allowed (reservation rule).</summary>
    NoBudget,

    /// <summary>Odysee 429 or circuit breaker open: budget frozen.</summary>
    RateLimited,

    /// <summary>Redirect target refused (shape, host, non-public DNS).</summary>
    InvalidTarget,

    /// <summary>Odysee in error.</summary>
    UpstreamError,

    /// <summary>This claim's probe did not get a direct 206 (10 min memory): no URL is given.</summary>
    ProbeFailed,
}

/// <summary>Result of a resolution. NEVER LOG <see cref="Url"/> IN CLEAR.</summary>
/// <param name="Status">Outcome.</param>
/// <param name="Url">Signed URL (if Ok).</param>
/// <param name="SdHash">File fingerprint (fresh claim), if known.</param>
/// <param name="Size">Size announced by the claim, if known.</param>
/// <param name="Reason">Reason of the guard.</param>
/// <param name="FromCache">True if the URL comes from the cache.</param>
/// <param name="ExpiresAt">Announced expiry (<c>rss_exp</c>), if known.</param>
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
/// Resolves a claim's signed URL (ADR-003 §3b, §3c, §8, §9): fresh claim (under 60 s) -> financial guard ->
/// reservation rule (<see cref="RateLimiter.CanResolve"/>) -> RSS route (<see cref="IOdyseeStreamLocator"/>, one HEAD
/// without redirect) -> target validation (<see cref="RedirectTargetValidator"/>, DNS "all public addresses",
/// reserve M1) -> cache <c>min(5 min, rss_exp - 90 s)</c> shared between users.
/// </summary>
public sealed class SignedUrlResolver
{
    /// <summary>Margin before <c>rss_exp</c>.</summary>
    public static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(90);

    /// <summary>Maximum age of a claim used by the guard before an RSS resolution.</summary>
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
    /// <param name="catalog">Odysee catalog (fresh claim).</param>
    /// <param name="locator">RSS route.</param>
    /// <param name="limiter">Budget.</param>
    /// <param name="validator">Target validation.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="metrics">Counters (optional).</param>
    /// <param name="time">Clock (null = system).</param>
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
    /// Resolves the signed URL.
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="commit">Cache as soon as validated (false for the probe: the cache waits for a 206, RS-M9).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The result.</returns>
    public async Task<SignedUrlResult> ResolveAsync(string claimId, bool commit, CancellationToken cancellationToken)
    {
        if (!ClaimAccessGuard.IsClaimId(claimId))
        {
            return Result(SignedUrlStatus.NotFound, ClaimAccessReason.Invalid);
        }

        var now = _time.GetUtcNow();
        if (commit && HasProbeFailed(claimId))
        {
            // Review L7, F1: without a probe 206, neither a readable source nor a 302.
            return Result(SignedUrlStatus.ProbeFailed, ClaimAccessReason.Allowed);
        }

        var cachedUrl = _urls.TryGetValue(claimId, out var cached) && cached.Until > now;
        if (!cachedUrl)
        {
            _urls.TryRemove(claimId, out _);
            if (_negative.TryGetValue(claimId, out var failed) && failed.Until > now)
            {
                // Review L7, F2: a recent failure is served again without a network call.
                return Result(failed.Status, ClaimAccessReason.Allowed);
            }
        }

        // The claim is re-read if older than 60 s: the financial guard applies to the current state (ADR-003 §9), including
        // when the URL comes from the cache (review L7, F3).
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
        _logger.LogDebug("RSS resolution of {ClaimId}", claimId);
        try
        {
            located = await _locator.LocateAsync(verified, cancellationToken).ConfigureAwait(false);
        }
        catch (OdyseeApiException ex)
        {
            if (ex.Kind is not (OdyseeApiErrorKind.CircuitOpen or OdyseeApiErrorKind.Transport or OdyseeApiErrorKind.Timeout))
            {
                // The request reached Odysee: the cost is incurred.
                _limiter.RecordResolution(claimId);
            }

            return Failure(ex, claimId, now);
        }

        _limiter.RecordResolution(claimId);
        if (located is null)
        {
            _logger.LogWarning("Odysee stream not found for {ClaimId}", claimId);
            return Negative(claimId, SignedUrlStatus.NotFound, ClaimAccessReason.Allowed, now);
        }

        var refusal = await _validator.ValidateAsync(located.Url, cancellationToken).ConfigureAwait(false);
        if (refusal != RedirectRefusal.None)
        {
            _metrics?.Increment(PluginCounter.RedirectTargetsRejected);
            _logger.LogWarning("Odysee redirect target refused for {ClaimId}: {Refusal}", claimId, refusal);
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
    /// Caches a validated signed URL (after the probe's 206, where applicable).
    /// </summary>
    /// <param name="claimId">Claim.</param>
    /// <param name="result">Result <see cref="SignedUrlStatus.Ok"/>.</param>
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
    /// Notes that a probe did not get a direct 206 (review L7, F1): for 10 min, this claim has no readable source
    /// and the loopback endpoint answers 404. Any cached URL is forgotten.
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

    /// <summary>Tells whether this claim's probe recently failed (without a 206).</summary>
    /// <param name="claimId">Claim.</param>
    /// <returns>True if the failure memory is active.</returns>
    public bool HasProbeFailed(string claimId)
        => _probeFailed.TryGetValue(claimId, out var until) && until > _time.GetUtcNow();

    /// <summary>Forgets a claim's signed URL.</summary>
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

        _logger.LogWarning("Odysee resolution failed: {Kind}", ex.Kind);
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
