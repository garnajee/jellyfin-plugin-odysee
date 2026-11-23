// Voie RSS : HEAD sur https://odysee.com/$/rss/media/{name}/{claimId}/{sd6}.mp4 SANS suivre la redirection,
// lecture du Location signé (player.odycdn.com, rss_exp ≈ +600 s). Testé le 2026-11-19 (api-inventory §4.3).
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
/// <see cref="IOdyseeStreamLocator"/> par la pièce jointe RSS publique. N'accepte qu'un
/// <see cref="VerifiedFreeClaim"/> : aucune URL RSS sans garde, par construction.
/// </summary>
/// <remarks>
/// Un seul <c>HEAD</c>, jamais de réessai (ADR-001 §5), client sans redirection. Le <c>Location</c> est validé par
/// <see cref="OdyseeUrls.TryValidateSignedRedirect"/> (RS-M9) ; une cible refusée lève
/// <see cref="OdyseeApiErrorKind.UntrustedRedirect"/>. Aucun cache ici : l'appelant ne met en cache que le résultat
/// d'un appel réussi, donc jamais un 3xx refusé.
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
    /// <param name="httpClientFactory">Fabrique HTTP.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    /// <param name="metrics">Compteurs (optionnel).</param>
    /// <param name="recentErrors">Dernières erreurs (optionnel).</param>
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
                // Observé pour les claims protégés (api-inventory §4.3) ; ici le claim a passé la garde.
                return null;
            }

            if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.MovedPermanently or HttpStatusCode.PermanentRedirect))
            {
                throw OdyseeHttpErrors.FromResponse(Operation, response, _timeProvider.GetUtcNow());
            }

            // Un Location relatif n'est pas résolu : il ne peut pas désigner un hôte CDN de la liste blanche.
            if (!OdyseeUrls.TryValidateSignedRedirect(response.Headers.Location, out var signed) || signed is null)
            {
                throw OdyseeHttpErrors.InvalidRedirect(Operation);
            }

            return new SignedStreamUrl(signed, OdyseeUrls.ReadRssExpiry(signed));
        }

        return _executor.ExecuteAsync(Operation, false, HeadAsync, cancellationToken);
    }
}
