// EXTERNAL search provider since v0.4.2 (was internal): SearchManager v12.4 (L76-121) returns the external results
// whenever at least one survives the user-access filter and drops every internal one. With an external search plugin such
// as Meilisearch (IExternalSearchProvider, docs/phase3/v042-meilisearch-compat.md), an internal Odysee provider lost its
// results each time that plugin also matched the term. As an external provider it is merged with the other external ones
// (best score per item, L266-297); without any other external provider, it only answers prefixed terms, which the SQL
// provider does not match anyway, and an empty answer leaves the internal (SQL) results untouched.
// Discovery: ApplicationHost.FindParts -> GetExports<ISearchProvider>() (v12.4 L748), constructor injection:
// the instance carries NO state; everything lives in singletons registered by PluginServiceRegistrator. No
// parameter depends, even indirectly, on IChannelManager (ADR-002 §7, startup finding of 2026-11-23).
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Diagnostics;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>
/// Odysee search (lighthouse) exposed in Jellyfin's global search (ADR-002 §7 and §8).
/// </summary>
public sealed partial class OdyseeSearchProvider : IExternalSearchProvider
{
    /// <summary>
    /// Maximum wait of a search (ADR-002 §8): covers the creation and refresh of the items. Raised from 6 s to 12 s
    /// because a cold Odysee hydration took up to 6.7 s in the v0.4.1 container validation, which returned an empty
    /// first search. The host imposes no provider timeout (SearchManager.cs, v12.4).
    /// </summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(12);

    /// <summary>
    /// Maximum score, above the 0-100 scale of the other providers (SQL: 100/80/75/50, Meilisearch: ranking score x 100):
    /// SearchManager merges the external providers and keeps only the best <c>limit</c> candidates by score (L285-297), so a
    /// lower score let another external provider's incidental matches push the Odysee results out of an explicitly
    /// prefixed search. Only prefixed terms are answered, so no local search is ever outranked.
    /// </summary>
    internal const float MaxScore = 150f;

    private const int MinTermLength = 3;
    private const int MaxTermLength = 100;
    private const int MaxLookupLength = 300;

    private readonly SearchFolderStore _store;
    private readonly SearchMaterializer _materializer;
    private readonly ISearchHost _host;
    private readonly ISearchPrincipalAccessor _principal;
    private readonly IItemIdentityProvider _identity;
    private readonly OdyseeItemLookup _lookup;
    private readonly PluginMetrics _metrics;
    private readonly ILogger<OdyseeSearchProvider> _logger;
    private readonly TimeProvider _time;
    private readonly TimeSpan _wait;
    private readonly IOdyseeSettings? _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeSearchProvider"/> class.
    /// </summary>
    /// <param name="store">In-memory search folders.</param>
    /// <param name="materializer">Materialization.</param>
    /// <param name="host">Host operations.</param>
    /// <param name="principal">Request identity.</param>
    /// <param name="identity">Item identity (silent search without an identity key).</param>
    /// <param name="lookup">Channel Id.</param>
    /// <param name="metrics">Counters.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="time">Clock.</param>
    /// <param name="settings">Settings (master switch).</param>
    [ActivatorUtilitiesConstructor]
    public OdyseeSearchProvider(
        SearchFolderStore store,
        SearchMaterializer materializer,
        ISearchHost host,
        ISearchPrincipalAccessor principal,
        IItemIdentityProvider identity,
        OdyseeItemLookup lookup,
        PluginMetrics metrics,
        ILogger<OdyseeSearchProvider> logger,
        TimeProvider time,
        IOdyseeSettings? settings = null)
        : this(store, materializer, host, principal, identity, lookup, metrics, logger, time, DefaultWait, settings)
    {
    }

    internal OdyseeSearchProvider(
        SearchFolderStore store,
        SearchMaterializer materializer,
        ISearchHost host,
        ISearchPrincipalAccessor principal,
        IItemIdentityProvider identity,
        OdyseeItemLookup lookup,
        PluginMetrics metrics,
        ILogger<OdyseeSearchProvider> logger,
        TimeProvider time,
        TimeSpan wait,
        IOdyseeSettings? settings = null)
    {
        _settings = settings;
        _store = store;
        _materializer = materializer;
        _host = host;
        _principal = principal;
        _identity = identity;
        _lookup = lookup;
        _metrics = metrics;
        _logger = logger;
        _time = time;
        _wait = wait;
    }

    private bool IsActive => (_settings?.Enabled ?? true) && (_settings?.OdyseeSearchEnabled ?? true);

    private string Prefix => _settings?.SearchPrefix ?? ConfigurationValidator.DefaultSearchPrefix;

    private string ChannelPrefix => _settings?.ChannelSearchPrefix ?? ConfigurationValidator.DefaultChannelSearchPrefix;

    /// <inheritdoc />
    public string Name => "Odysee";

    /// <inheritdoc />
    public MetadataPluginType Type => MetadataPluginType.SearchProvider;

    /// <inheritdoc />
    public int Priority => 200; // order among the external providers only; results are merged by score

    /// <inheritdoc />
    /// <remarks>
    /// Mandatory prefix (v0.2.0 step B): without <c>ody:</c> or <c>ody-chan:</c> (both configurable, v0.4.0), false,
    /// hence no Odysee call or item created; the host's SQL search stays alone. Counter
    /// <see cref="PluginCounter.SearchPrefixMiss"/>.
    /// </remarks>
    public bool CanSearch(SearchProviderQuery query)
    {
        if (!IsActive || !_identity.IsAvailable || query is null)
        {
            return false;
        }

        if (MatchPrefix(query.SearchTerm, out var channelsOnly) is not { } prefix)
        {
            if (!string.IsNullOrWhiteSpace(query.SearchTerm))
            {
                _metrics.Increment(PluginCounter.SearchPrefixMiss);
            }

            return false;
        }

        return IsEligible(query, _lookup.IsOdyseeChannel, prefix, channelsOnly);
    }

    /// <summary>
    /// Strips the Odysee search prefix from a term: case-insensitive, spaces tolerated before, inside and after the
    /// prefix (<c>ody:linux</c>, <c>  ODY : linux</c>).
    /// </summary>
    /// <param name="term">Raw term.</param>
    /// <param name="prefix">Prefix (<c>ody:</c> by default).</param>
    /// <returns>The term without the prefix (edge spaces removed), or null if the term does not start with the prefix.</returns>
    public static string? StripPrefix(string? term, string prefix)
    {
        ArgumentException.ThrowIfNullOrEmpty(prefix);
        if (string.IsNullOrWhiteSpace(term))
        {
            return null;
        }

        var i = 0;
        foreach (var expected in prefix)
        {
            while (i < term.Length && char.IsWhiteSpace(term[i]))
            {
                i++;
            }

            if (i >= term.Length || char.ToLowerInvariant(term[i]) != char.ToLowerInvariant(expected))
            {
                return null;
            }

            i++;
        }

        return term[i..].Trim();
    }

    /// <summary>
    /// Strict filter: the web client fires ~7 /Items?searchTerm= requests in parallel and Android TV ~15; we answer
    /// only requests likely to display channel videos (Jellyfin type "Video").
    /// </summary>
    /// <param name="query">Query.</param>
    /// <param name="isOdyseeChannel">Tells whether an Id is that of a private channel of the plugin.</param>
    /// <returns>True if eligible.</returns>
    public static bool IsEligible(SearchProviderQuery query, Func<Guid, bool> isOdyseeChannel)
        => IsEligible(query, isOdyseeChannel, ConfigurationValidator.DefaultSearchPrefix);

    /// <summary>
    /// Strict filter with prefix: the term must start with <paramref name="prefix"/>, and what follows must be at least
    /// 3 characters.
    /// </summary>
    /// <param name="query">Query.</param>
    /// <param name="isOdyseeChannel">Tells whether an Id is that of a private channel of the plugin.</param>
    /// <param name="prefix">Odysee search prefix.</param>
    /// <returns>True if eligible.</returns>
    public static bool IsEligible(SearchProviderQuery query, Func<Guid, bool> isOdyseeChannel, string prefix)
        => IsEligible(query, isOdyseeChannel, prefix, channelsOnly: false);

    /// <summary>
    /// Strict filter with prefix and result kind (v0.4.1). A video search (<c>ody:</c>) answers the requests that may
    /// display videos (type "Video"), as before. A channel-only search (<c>ody-chan:</c>) answers only the requests that
    /// explicitly ask for playlists: each channel found is shown as a private playlist (spike v0.4.1,
    /// <c>docs/phase3/v041-spike-results.md</c>). The default search query of Jellyfin Web 12.4 lists <c>Playlist</c>;
    /// its "Videos" query (no type, media type Video) would show the same playlists a second time, so it is not answered.
    /// </summary>
    /// <param name="query">Query.</param>
    /// <param name="isOdyseeChannel">Tells whether an Id is that of a private channel of the plugin.</param>
    /// <param name="prefix">Matched prefix.</param>
    /// <param name="channelsOnly">True for the channel-only prefix.</param>
    /// <returns>True if eligible.</returns>
    public static bool IsEligible(SearchProviderQuery query, Func<Guid, bool> isOdyseeChannel, string prefix, bool channelsOnly)
    {
        if (!IsEligibleRequest(query, isOdyseeChannel, prefix))
        {
            return false;
        }

        return channelsOnly ? AcceptsPlaylists(query) : AcceptsVideos(query);
    }

    /// <summary>
    /// Indicates whether a request explicitly asks for playlists (no media type filter).
    /// </summary>
    /// <param name="query">Query.</param>
    /// <returns>True if accepted.</returns>
    internal static bool AcceptsPlaylists(SearchProviderQuery query)
        => query.IncludeItemTypes.Contains(BaseItemKind.Playlist)
            && !query.ExcludeItemTypes.Contains(BaseItemKind.Playlist)
            && query.MediaTypes.Length == 0;

    private static bool AcceptsVideos(SearchProviderQuery query)
        => (query.IncludeItemTypes.Length == 0 || query.IncludeItemTypes.Contains(BaseItemKind.Video))
            && !query.ExcludeItemTypes.Contains(BaseItemKind.Video)
            && (query.MediaTypes.Length == 0 || query.MediaTypes.Contains(MediaType.Video));

    private static bool IsEligibleRequest(SearchProviderQuery query, Func<Guid, bool> isOdyseeChannel, string prefix)
    {
        ArgumentNullException.ThrowIfNull(isOdyseeChannel);
        ArgumentNullException.ThrowIfNull(query);
        if (query.UserId is null || query.UserId.Value.Equals(Guid.Empty))
        {
            return false;
        }

        var term = NormalizeTerm(StripPrefix(query.SearchTerm, prefix));
        if (term is null)
        {
            return false;
        }

        return query.ParentId is not Guid parent || parent.Equals(Guid.Empty) || isOdyseeChannel(parent);
    }

    /// <summary>
    /// Normalizes a term (lowercase, compacted spaces); null if too short.
    /// </summary>
    /// <param name="term">Raw term.</param>
    /// <returns>Normalized term or null.</returns>
    public static string? NormalizeTerm(string? term)
    {
        if (string.IsNullOrWhiteSpace(term))
        {
            return null;
        }

        var normalized = WhitespaceRegex().Replace(term.Trim(), " ").ToLowerInvariant();
        if (normalized.Length > MaxTermLength)
        {
            normalized = normalized[..MaxTermLength];
        }

        return normalized.Length >= MinTermLength ? normalized : null;
    }

    /// <summary>
    /// Search term kept as typed (original case, compacted spaces): URLs and claim Ids
    /// are analyzed there before any lowercasing.
    /// </summary>
    /// <param name="term">Raw term.</param>
    /// <returns>The term, or null.</returns>
    internal static string? LookupTerm(string? term)
    {
        if (string.IsNullOrWhiteSpace(term))
        {
            return null;
        }

        var collapsed = WhitespaceRegex().Replace(term.Trim(), " ");
        return collapsed.Length > MaxLookupLength ? collapsed[..MaxLookupLength] : collapsed;
    }

    /// <inheritdoc />
    /// <remarks>
    /// NEVER throws, cancellation included (RS-M4): SearchManager logs any exception as Warning WITH the term
    /// (<c>SearchManager.cs</c> L319-323). Returns the partial list available at the deadline or on cancellation.
    /// </remarks>
    public async Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery query, CancellationToken cancellationToken)
    {
        SearchEntry? entry = null;
        try
        {
            // Prefix re-checked here (SearchManager calls CanSearch first): without it, no quota, no entry, no call.
            var channelsOnly = false;
            var prefix = query is null ? null : MatchPrefix(query.SearchTerm, out channelsOnly);
            var stripped = prefix is null ? null : StripPrefix(query!.SearchTerm, prefix);
            if (query is null || NormalizeTerm(stripped) is not { } term || LookupTerm(stripped) is not { } lookup || query.UserId is not Guid requested || requested == Guid.Empty || !IsActive || !_identity.IsAvailable)
            {
                return Array.Empty<SearchResult>();
            }

            // RS-M5: identity read from the principal only. Different request userId, API key or no context: anonymous.
            var principal = _principal.Resolve(out var reason);
            var effective = principal is Guid p && p == requested ? p : Guid.Empty;
            if (principal is not null && effective == Guid.Empty)
            {
                reason = "different userId";
            }

            _logger.LogDebug("Odysee search: search identity: {Identity} (reason: {Reason})", effective == Guid.Empty ? "anonymous" : "session", reason);

            // Access control, kept although SearchManager also filters external results by user access (L95-107): all identities involved.
            if (!_host.IsVisibleTo(requested) || (principal is Guid other && other != requested && !_host.IsVisibleTo(other)))
            {
                return Array.Empty<SearchResult>();
            }

            // Results live in the user's private channel (ADR-002 §9): session identity required
            // (no more anonymous search), slot required (pool full: no result).
            if (effective == Guid.Empty || _host.SlotOf(effective) is not { } slot)
            {
                return Array.Empty<SearchResult>();
            }

            var acquisition = _store.Acquire(effective, term, lookup, slot, channelsOnly);
            entry = acquisition.Entry;
            if (acquisition.Refused)
            {
                _metrics.Increment(PluginCounter.SearchQuotaRefused);
            }

            if (entry is null)
            {
                return Array.Empty<SearchResult>();
            }

            if (acquisition.Created)
            {
                _materializer.Start(entry);
            }

            try
            {
                // The "in flight" entry is never removed here: only materialization ends it.
                await entry.Done.Task.WaitAsync(_wait, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception)
            {
                _metrics.Increment(PluginCounter.SearchServedPartially);
            }

            return Build(entry, query.Limit);
        }
        catch (Exception ex)
        {
            // Never the exception (it may carry the term): type and fingerprint only.
            _logger.LogDebug("Odysee search: error ({Type}) [{Fingerprint}]", ex.GetType().Name, entry?.Fingerprint[..8]);
            return entry is null ? Array.Empty<SearchResult>() : Build(entry, query?.Limit);
        }
    }

    /// <inheritdoc />
    /// <remarks>Same answer as <see cref="SearchAsync(SearchProviderQuery, CancellationToken)"/>, which never throws.</remarks>
    async IAsyncEnumerable<SearchResult> IExternalSearchProvider.SearchAsync(SearchProviderQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var result in await SearchAsync(query, cancellationToken).ConfigureAwait(false))
        {
            yield return result;
        }
    }

    /// <summary>
    /// Finds which Odysee prefix a term starts with: the general one (videos and channels) or the channel-only one. The
    /// two prefixes never overlap (<see cref="ConfigurationValidator.ArePrefixesCompatible"/>), so at most one matches.
    /// </summary>
    /// <param name="term">Raw term.</param>
    /// <param name="channelsOnly">True when the channel-only prefix matched.</param>
    /// <returns>The matching prefix, or null.</returns>
    internal string? MatchPrefix(string? term, out bool channelsOnly)
    {
        channelsOnly = false;
        if (StripPrefix(term, Prefix) is not null)
        {
            return Prefix;
        }

        if (StripPrefix(term, ChannelPrefix) is not null)
        {
            channelsOnly = true;
            return ChannelPrefix;
        }

        return null;
    }

    private static List<SearchResult> Build(SearchEntry entry, int? limit)
    {
        var ids = entry.Snapshot();
        var take = limit is > 0 ? Math.Min(limit.Value, ids.Count) : ids.Count;
        return ids.Take(take).Select((id, index) => new SearchResult(id, MaxScore - (index * 0.01f))).ToList();
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
