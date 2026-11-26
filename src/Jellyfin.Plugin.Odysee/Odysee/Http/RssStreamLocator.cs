// RSS route: HEAD on https://odysee.com/$/rss/media/{name}/{claimId}/{sd6}.mp4 WITHOUT following the redirect,
// reading the signed Location (player.odycdn.com, rss_exp ~ +600 s). Tested on 2026-11-19 (api-inventory §4.3).
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Odysee.Http;

/// <summary>
/// <see cref="IOdyseeStreamLocator"/> through the public RSS attachment. Only accepts a
/// <see cref="VerifiedFreeClaim"/>: no RSS URL without the guard, by construction.
/// </summary>
/// <remarks>
/// A single <c>HEAD</c>, never retried (ADR-001 §5), client without redirects. The <c>Location</c> is validated by
/// <see cref="OdyseeUrls.TryValidateSignedRedirect"/> (RS-M9); a refused target raises
/// <see cref="OdyseeApiErrorKind.UntrustedRedirect"/>. No cache here: the caller only caches the result
/// of a successful call, hence never a refused 3xx.
/// </remarks>
public sealed class RssStreamLocator : IOdyseeStreamLocator
{
    private const string Operation = "rss.head";

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;
    private readonly PluginMetrics? _metrics;
    private readonly OdyseeCallExecutor _executor;

    /// <summary>
    /// Initializes a new instance of the <see cref="RssStreamLocator"/> class.
    /// </summary>
    /// <param name="httpClientFactory">HTTP factory.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="timeProvider">Clock (null = system).</param>
    /// <param name="metrics">Counters (optional).</param>
    /// <param name="recentErrors">Latest errors (optional).</param>
    public RssStreamLocator(
        IHttpClientFactory httpClientFactory,
        ILogger<RssStreamLocator> logger,
        TimeProvider? timeProvider = null,
        PluginMetrics? metrics = null,
        RecentErrors? recentErrors = null)
    {
        _httpClientFactory = httpClientFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _metrics = metrics;
        _executor = new OdyseeCallExecutor(OdyseeCapability.Stream, _timeProvider, logger, metrics, recentErrors);
    }

    /// <inheritdoc />
    public Task<SignedStreamUrl?> LocateAsync(VerifiedFreeClaim claim, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var rssUrl = OdyseeUrls.BuildRssMediaUrl(claim);

        async Task<SignedStreamUrl?> HeadAsync(CancellationToken token)
        {
            _metrics?.Increment(PluginCounter.RssResolutions);
            var http = _httpClientFactory.CreateClient(OdyseeConstants.HttpClientNoRedirectName);
            using var request = new HttpRequestMessage(HttpMethod.Head, rssUrl);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // Observed for protected claims (api-inventory §4.3); here the claim passed the guard.
                return null;
            }

            if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.MovedPermanently or HttpStatusCode.PermanentRedirect))
            {
                throw OdyseeHttpErrors.FromResponse(Operation, response, _timeProvider.GetUtcNow());
            }

            // A relative Location is not resolved: it cannot designate an allow-listed CDN host.
            if (!OdyseeUrls.TryValidateSignedRedirect(response.Headers.Location, out var signed) || signed is null)
            {
                throw OdyseeHttpErrors.InvalidRedirect(Operation);
            }

            return new SignedStreamUrl(signed, OdyseeUrls.ReadRssExpiry(signed));
        }

        return _executor.ExecuteAsync(Operation, false, HeadAsync, cancellationToken);
    }
}
