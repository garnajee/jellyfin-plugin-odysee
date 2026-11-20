// PROTOTYPE phase 0
// Paramètres et formes de réponse : docs/odysee/api-inventory.md §2.1 (lighthouse), §2.2 (claim_search), §3 (resolve).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Odysee.Http;

/// <summary>
/// Implémentation HTTP de <see cref="IOdyseeClient"/> avec cache mémoire court.
/// </summary>
public sealed class OdyseeClient : IOdyseeClient
{
    /// <summary>
    /// Tags exclus côté serveur. Correspondance exacte seulement : la garde rattrape <c>c:purchase:&lt;prix&gt;</c>.
    /// Les tags « mature » sont une liste partielle (FE/ui/constants/tags.ts en contient davantage) : NON EXHAUSTIF.
    /// </summary>
    internal static readonly string[] ExcludedTags =
    [
        "c:members-only", "c:purchase", "c:rental", "c:unlisted",
        "mature", "nsfw", "porn", "xxx",
    ];

    private const int OverFetchFactor = 3;

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<OdyseeClient> _logger;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeClient"/> class.
    /// </summary>
    /// <param name="httpClientFactory">Fabrique HTTP.</param>
    /// <param name="cache">Cache mémoire.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="timeProvider">Horloge (null = système).</param>
    public OdyseeClient(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<OdyseeClient> logger, TimeProvider? timeProvider = null)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<OdyseeClaim>> GetTrendingAsync(int count, CancellationToken cancellationToken)
    {
        var parameters = BaseListParameters(count * OverFetchFactor);
        // Tendances : order_by du frontend (FE/ui/constants/claim_search.ts l. 30), testé fonctionnel.
        parameters["order_by"] = new[] { "trending_group", "trending_mixed" };
        return GetCachedListAsync("odysee:trending:" + count.ToString(CultureInfo.InvariantCulture), parameters, count, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<OdyseeClaim>> GetRecentAsync(int count, CancellationToken cancellationToken)
    {
        var parameters = BaseListParameters(count * OverFetchFactor);
        parameters["order_by"] = new[] { "release_time" };
        // Exclut les vidéos programmées (comme Roku).
        parameters["release_time"] = "<" + _timeProvider.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return GetCachedListAsync("odysee:recent:" + count.ToString(CultureInfo.InvariantCulture), parameters, count, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<OdyseeClaim>> SearchAsync(string term, int count, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(term);
        var key = "odysee:search:" + count.ToString(CultureInfo.InvariantCulture) + ":" + term;
        if (_cache.TryGetValue(key, out IReadOnlyList<OdyseeClaim>? cached) && cached is not null)
        {
            return cached;
        }

        var query = new Dictionary<string, string?>
        {
            ["s"] = term,
            ["size"] = (count * 2).ToString(CultureInfo.InvariantCulture),
            ["from"] = "0",
            ["claimType"] = "file",
            ["mediaType"] = "video",
            ["free_only"] = "true",
            ["nsfw"] = "false",
        };
        var url = QueryHelpers.AddQueryString(OdyseeUrls.LighthouseSearch, query);

        List<LighthouseHit>? hits;
        try
        {
            var client = _httpClientFactory.CreateClient(OdyseeConstants.HttpClientName);
            using var response = await client.GetAsync(new Uri(url), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new OdyseeApiException("lighthouse HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                hits = await JsonSerializer.DeserializeAsync<List<LighthouseHit>>(stream, _jsonOptions, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new OdyseeApiException("Échec de la recherche lighthouse.", ex);
        }

        var ids = (hits ?? new List<LighthouseHit>())
            .Select(h => h.ClaimId)
            .Where(ClaimAccessGuard.IsClaimId)
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        IReadOnlyList<OdyseeClaim> result = Array.Empty<OdyseeClaim>();
        if (ids.Count > 0)
        {
            // Enrichissement : lighthouse ne renvoie que des identifiants (api-inventory §2.1).
            var parameters = new Dictionary<string, object>
            {
                ["claim_ids"] = ids,
                ["page"] = 1,
                ["page_size"] = ids.Count,
                ["no_totals"] = true,
            };
            var claims = await ClaimSearchAsync(parameters, cancellationToken).ConfigureAwait(false);
            var byId = claims.Where(c => c.ClaimId is not null).GroupBy(c => c.ClaimId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var now = _timeProvider.GetUtcNow();
            result = ids
                .Select(id => byId.GetValueOrDefault(id))
                .Where(c => c is not null && ClaimAccessGuard.Evaluate(c, now).IsAllowed)
                .Select(c => c!)
                .Take(count)
                .ToList();
        }

        _cache.Set(key, result, OdyseeConstants.ResponseCacheDuration);
        return result;
    }

    /// <inheritdoc />
    public async Task<OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lbryUrl);
        var key = "odysee:resolve:" + lbryUrl;
        if (_cache.TryGetValue(key, out OdyseeClaim? cached))
        {
            return cached;
        }

        var parameters = new Dictionary<string, object> { ["urls"] = new[] { lbryUrl } };
        var result = await CallAsync<Dictionary<string, JsonElement>>("resolve", parameters, cancellationToken).ConfigureAwait(false);
        OdyseeClaim? claim = null;
        if (result is not null && result.TryGetValue(lbryUrl, out var element) && element.ValueKind == JsonValueKind.Object
            && !element.TryGetProperty("error", out _))
        {
            claim = element.Deserialize<OdyseeClaim>(_jsonOptions);
        }

        _cache.Set(key, claim, OdyseeConstants.ResponseCacheDuration);
        return claim;
    }

    /// <inheritdoc />
    public async Task<OdyseeClaim?> GetClaimByIdAsync(string claimId, TimeSpan maxAge, CancellationToken cancellationToken)
    {
        if (!ClaimAccessGuard.IsClaimId(claimId))
        {
            return null;
        }

        var key = "odysee:claim:" + claimId;
        var now = _timeProvider.GetUtcNow();
        if (_cache.TryGetValue(key, out CachedClaim? cached) && cached is not null && now - cached.FetchedAt <= maxAge)
        {
            return cached.Claim;
        }

        var parameters = new Dictionary<string, object>
        {
            ["claim_ids"] = new[] { claimId },
            ["page"] = 1,
            ["page_size"] = 1,
            ["no_totals"] = true,
        };
        var claims = await ClaimSearchAsync(parameters, cancellationToken).ConfigureAwait(false);
        var claim = claims.FirstOrDefault(c => string.Equals(c.ClaimId, claimId, StringComparison.Ordinal));
        _cache.Set(key, new CachedClaim(now, claim), OdyseeConstants.ResponseCacheDuration);
        return claim;
    }

    internal static Dictionary<string, object> BaseListParameters(int pageSize) => new()
    {
        ["page"] = 1,
        ["page_size"] = pageSize,
        ["claim_type"] = new[] { "stream" },
        ["stream_types"] = new[] { "video" },
        ["media_types"] = new[] { ClaimAccessGuard.AcceptedMediaType },
        ["has_source"] = true,
        ["fee_amount"] = "<=0",
        ["not_tags"] = ExcludedTags,
        ["no_totals"] = true,
        ["remove_duplicates"] = true,
    };

    private async Task<IReadOnlyList<OdyseeClaim>> GetCachedListAsync(string key, Dictionary<string, object> parameters, int count, CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(key, out IReadOnlyList<OdyseeClaim>? cached) && cached is not null)
        {
            return cached;
        }

        var claims = await ClaimSearchAsync(parameters, cancellationToken).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        List<OdyseeClaim> filtered = claims.Where(c => ClaimAccessGuard.Evaluate(c, now).IsAllowed).Take(count).ToList();
        _logger.LogDebug("claim_search {Key}: {Total} reçus, {Kept} gardés après la garde", key, claims.Count, filtered.Count);
        _cache.Set(key, filtered, OdyseeConstants.ResponseCacheDuration);
        return filtered;
    }

    private async Task<IReadOnlyList<OdyseeClaim>> ClaimSearchAsync(Dictionary<string, object> parameters, CancellationToken cancellationToken)
    {
        var result = await CallAsync<ClaimSearchResult>("claim_search", parameters, cancellationToken).ConfigureAwait(false);
        return result?.Items ?? new List<OdyseeClaim>();
    }

    private async Task<T?> CallAsync<T>(string method, Dictionary<string, object> parameters, CancellationToken cancellationToken)
        where T : class
    {
        var body = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = parameters,
            ["id"] = 1,
        });

        JsonRpcResponse<T>? rpc;
        try
        {
            var client = _httpClientFactory.CreateClient(OdyseeConstants.HttpClientName);
            using var content = new StringContent(body, Encoding.UTF8, "application/json-rpc");
            using var response = await client.PostAsync(new Uri(OdyseeUrls.ProxyBase + "?m=" + method), content, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new OdyseeApiException(method + " HTTP " + ((int)response.StatusCode).ToString(CultureInfo.InvariantCulture));
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                rpc = await JsonSerializer.DeserializeAsync<JsonRpcResponse<T>>(stream, _jsonOptions, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new OdyseeApiException("Échec de l'appel Odysee " + method + ".", ex);
        }

        if (rpc?.Error is not null)
        {
            // Erreurs transitoires possibles (api-inventory §2.2) : pas de nouvel essai dans le prototype.
            throw new OdyseeApiException(method + " JSON-RPC " + rpc.Error.Code.ToString(CultureInfo.InvariantCulture) + ": " + rpc.Error.Message);
        }

        return rpc?.Result;
    }

    private sealed record CachedClaim(DateTimeOffset FetchedAt, OdyseeClaim? Claim);
}
