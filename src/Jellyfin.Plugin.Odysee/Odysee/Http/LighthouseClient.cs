// Paramètres et forme de réponse : docs/odysee/api-inventory.md §2.1 (lighthouse).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Odysee.Http;

/// <summary>
/// Recherche plein texte par lighthouse. Ne renvoie que des identifiants de claims valides ; le terme n'apparaît
/// dans aucun message d'erreur ni journal. La réponse est lue en flux : son <c>Content-Type</c> est atypique
/// (<c>application/json; …; application/x-www-form-urlencoded</c>, api-inventory §2.1).
/// </summary>
public sealed class LighthouseClient : IOdyseeTextSearchApi, IOdyseeChannelSearchApi
{
    /// <summary>Plafond de taille de page posé par le plugin (pas une limite documentée de lighthouse).</summary>
    internal const int MaxPageSize = 50;

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;
    private readonly OdyseeCallExecutor _executor;

    /// <summary>
    /// Initializes a new instance of the <see cref="LighthouseClient"/> class.
    /// </summary>
    /// <param name="httpClientFactory">Fabrique HTTP.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    /// <param name="metrics">Compteurs (optionnel).</param>
    /// <param name="recentErrors">Dernières erreurs (optionnel).</param>
    public LighthouseClient(
        IHttpClientFactory httpClientFactory,
        ILogger<LighthouseClient> logger,
        TimeProvider? timeProvider = null,
        PluginMetrics? metrics = null,
        RecentErrors? recentErrors = null)
    {
        _httpClientFactory = httpClientFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _executor = new OdyseeCallExecutor(OdyseeCapability.Search, _timeProvider, logger, metrics, recentErrors);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> SearchAsync(string term, int from, int size, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(term);
        var query = new Dictionary<string, string?>
        {
            ["s"] = term,
            ["size"] = Math.Clamp(size, 1, MaxPageSize).ToString(CultureInfo.InvariantCulture),
            ["from"] = Math.Max(from, 0).ToString(CultureInfo.InvariantCulture),
            ["claimType"] = "file",
            ["mediaType"] = "video",
            ["free_only"] = "true",
            ["nsfw"] = "false",
        };
        return SendAsync(query, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>claimType=channel</c> (api-inventory §2.1, testé le 2026-11-24) ; <c>mediaType</c> et <c>free_only</c> ne
    /// s'appliquent pas aux chaînes. Les chaînes matures sont exclues par <c>nsfw=false</c> puis par la garde à
    /// l'hydratation.
    /// </remarks>
    public Task<IReadOnlyList<string>> SearchChannelsAsync(string term, int from, int size, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(term);
        var query = new Dictionary<string, string?>
        {
            ["s"] = term,
            ["size"] = Math.Clamp(size, 1, MaxPageSize).ToString(CultureInfo.InvariantCulture),
            ["from"] = Math.Max(from, 0).ToString(CultureInfo.InvariantCulture),
            ["claimType"] = "channel",
            ["nsfw"] = "false",
        };
        return SendAsync(query, cancellationToken);
    }

    private async Task<IReadOnlyList<string>> SendAsync(Dictionary<string, string?> query, CancellationToken cancellationToken)
    {
        var url = new Uri(QueryHelpers.AddQueryString(OdyseeUrls.LighthouseSearch, query));

        async Task<List<LighthouseHit>?> SendOnceAsync(CancellationToken token)
        {
            var client = _httpClientFactory.CreateClient(OdyseeConstants.HttpClientName);
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw OdyseeHttpErrors.FromResponse("lighthouse.search", response, _timeProvider.GetUtcNow());
            }

            if (response.Content.Headers.ContentLength > OdyseeConstants.MaxResponseBytes)
            {
                throw OdyseeHttpErrors.Parse("lighthouse.search");
            }

            var inner = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var stream = new LimitedReadStream(inner, OdyseeConstants.MaxResponseBytes, "lighthouse.search");
            await using (stream.ConfigureAwait(false))
            {
                return await JsonSerializer.DeserializeAsync<List<LighthouseHit>>(stream, _jsonOptions, token).ConfigureAwait(false);
            }
        }

        var hits = await _executor.ExecuteAsync("lighthouse.search", true, SendOnceAsync, cancellationToken).ConfigureAwait(false);

        return (hits ?? new List<LighthouseHit>())
            .Where(h => h is not null)
            .Select(h => h.ClaimId)
            .Where(ClaimAccessGuard.IsClaimId)
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }
}
