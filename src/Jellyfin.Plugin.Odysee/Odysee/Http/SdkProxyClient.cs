// Paramètres et formes de réponse : docs/odysee/api-inventory.md §2.2 (claim_search), §3 (resolve).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Odysee.Http;

/// <summary>
/// Catalogue Odysee par le proxy SDK (<c>claim_search</c>, <c>resolve</c>), lecture seule. Les claims renvoyés sont
/// BRUTS : la garde est appliquée par l'appelant. Aucune redirection n'est suivie (client nommé sans redirection) ;
/// un 3xx est une erreur <see cref="OdyseeApiErrorKind.Http"/>.
/// </summary>
public sealed class SdkProxyClient : IOdyseeCatalogApi
{
    /// <summary>Plafond de taille de page posé par le plugin (pas une limite documentée d'Odysee).</summary>
    internal const int MaxPageSize = 100;

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;
    private readonly OdyseeCallExecutor _executor;

    /// <summary>
    /// Initializes a new instance of the <see cref="SdkProxyClient"/> class.
    /// </summary>
    /// <param name="httpClientFactory">Fabrique HTTP.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    /// <param name="metrics">Compteurs (optionnel).</param>
    /// <param name="recentErrors">Dernières erreurs (optionnel).</param>
    public SdkProxyClient(
        IHttpClientFactory httpClientFactory,
        ILogger<SdkProxyClient> logger,
        TimeProvider? timeProvider = null,
        PluginMetrics? metrics = null,
        RecentErrors? recentErrors = null)
    {
        _httpClientFactory = httpClientFactory;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _executor = new OdyseeCallExecutor(OdyseeCapability.Catalog, _timeProvider, logger, metrics, recentErrors);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OdyseeClaim>> SearchClaimsAsync(ClaimQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parameters = BuildSearchParameters(query, _timeProvider.GetUtcNow());
        if (parameters is null)
        {
            return Array.Empty<OdyseeClaim>();
        }

        var result = await CallAsync<ClaimSearchResult>("claim_search", parameters, cancellationToken).ConfigureAwait(false);
        return result?.Items ?? new List<OdyseeClaim>();
    }

    /// <inheritdoc />
    public async Task<OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lbryUrl);
        var parameters = new Dictionary<string, object> { ["urls"] = new[] { lbryUrl } };
        var result = await CallAsync<Dictionary<string, JsonElement>>("resolve", parameters, cancellationToken).ConfigureAwait(false);
        if (result is not null && result.TryGetValue(lbryUrl, out var element) && element.ValueKind == JsonValueKind.Object
            && !element.TryGetProperty("error", out _))
        {
            return element.Deserialize<OdyseeClaim>(_jsonOptions);
        }

        return null;
    }

    /// <summary>
    /// Traduit une requête neutre en paramètres <c>claim_search</c>. Renvoie null si la requête ne peut rien
    /// retourner (hydratation sans aucun identifiant valide) : aucun appel n'est alors émis.
    /// </summary>
    /// <param name="query">Requête.</param>
    /// <param name="now">Instant courant (borne des publications récentes).</param>
    /// <returns>Les paramètres, ou null.</returns>
    internal static Dictionary<string, object>? BuildSearchParameters(ClaimQuery query, DateTimeOffset now)
    {
        var ids = query.ClaimIds.Where(ClaimAccessGuard.IsClaimId).Distinct(StringComparer.Ordinal).Take(MaxPageSize).ToList();
        if (query.Order == ClaimOrder.AsRequested)
        {
            if (ids.Count == 0)
            {
                return null;
            }

            // Hydratation : aucun filtre de type ni de prix, pour que la garde voie (et explique) chaque claim.
            return new Dictionary<string, object>
            {
                ["claim_ids"] = ids,
                ["page"] = 1,
                ["page_size"] = ids.Count,
                ["no_totals"] = true,
            };
        }

        var parameters = new Dictionary<string, object>
        {
            ["page"] = 1,
            ["page_size"] = Math.Clamp(query.PageSize, 1, MaxPageSize),
            ["claim_type"] = new[] { "stream" },
            ["stream_types"] = new[] { "video" },
            ["media_types"] = new[] { ClaimAccessGuard.AcceptedMediaType },
            ["has_source"] = true,
            ["no_totals"] = true,
            ["remove_duplicates"] = true,
        };
        if (query.FreeOnly)
        {
            parameters["fee_amount"] = "<=0";
            parameters["not_tags"] = ContentPolicy.CatalogExcludedTags;
        }

        if (ids.Count > 0)
        {
            parameters["claim_ids"] = ids;
        }

        var channelIds = query.ChannelIds.Where(ClaimAccessGuard.IsClaimId).Distinct(StringComparer.Ordinal).ToList();
        if (channelIds.Count > 0)
        {
            parameters["channel_ids"] = channelIds;
        }

        if (query.Order == ClaimOrder.Recent)
        {
            parameters["order_by"] = new[] { "release_time" };

            // Exclut les vidéos programmées (comme Roku).
            parameters["release_time"] = "<" + now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            // Tendances : order_by du frontend (FE/ui/constants/claim_search.ts l. 30), testé fonctionnel.
            parameters["order_by"] = new[] { "trending_group", "trending_mixed" };
        }

        return parameters;
    }

    private Task<T?> CallAsync<T>(string method, Dictionary<string, object> parameters, CancellationToken cancellationToken)
        where T : class
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters,
            ["id"] = 1,
        });

        // Lecture idempotente : un réessai est permis (ADR-001 §5).
        async Task<T?> SendAsync(CancellationToken token)
        {
            var client = _httpClientFactory.CreateClient(OdyseeConstants.HttpClientName);
            using var content = new StringContent(body, Encoding.UTF8, "application/json-rpc");
            using var response = await client.PostAsync(new Uri(OdyseeUrls.ProxyBase + "?m=" + method), content, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw OdyseeHttpErrors.FromResponse(method, response, _timeProvider.GetUtcNow());
            }

            var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var rpc = await JsonSerializer.DeserializeAsync<JsonRpcResponse<T>>(stream, _jsonOptions, token).ConfigureAwait(false)
                    ?? throw OdyseeHttpErrors.Parse(method);
                if (rpc.Error is not null)
                {
                    throw OdyseeHttpErrors.JsonRpc(method, rpc.Error.Code, rpc.Error.Message);
                }

                return rpc.Result;
            }
        }

        return _executor.ExecuteAsync(method, true, SendAsync, cancellationToken);
    }
}
