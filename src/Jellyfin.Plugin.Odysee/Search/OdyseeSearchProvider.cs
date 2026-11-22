// PROTOTYPE phase 0
// Fournisseur de recherche interne (fusionné avec SqlSearchProvider par SearchManager v12.4 L78-121, L266-297).
// Les fournisseurs ne renvoient que des Id d'éléments DÉJÀ en base : on matérialise donc les résultats Odysee
// via le seul point d'entrée public de création d'éléments de canal, IChannelManager.GetChannelItemsInternal,
// appliqué à un dossier de canal caché propre au terme (ExternalId = "search:<terme>").
// Découverte : ApplicationHost.FindParts → GetExports<ISearchProvider>() (v12.4 L748), injection par constructeur.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Filters;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>
/// Recherche Odysee (lighthouse) exposée dans la recherche globale de Jellyfin.
/// </summary>
public sealed partial class OdyseeSearchProvider : IInternalSearchProvider, IDisposable
{
    /// <summary>Score maximal : modéré pour ne pas écraser les correspondances locales (SQL : 100/80/75/50).</summary>
    internal const float MaxScore = 40f;

    private const int MinTermLength = 3;
    private const int MaxTermLength = 100;

    private readonly ILibraryManager _libraryManager;
    private readonly IChannelManager _channelManager;
    private readonly IUserManager _userManager;
    private readonly IMemoryCache _cache;
    private readonly OdyseeItemLookup _lookup;
    private readonly ILogger<OdyseeSearchProvider> _logger;
    private readonly ConcurrentDictionary<string, Lazy<Task<Guid[]>>> _inflight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _materializeLock = new(1, 1);
    private int _l0Req;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeSearchProvider"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="channelManager">Canaux.</param>
    /// <param name="userManager">Utilisateurs.</param>
    /// <param name="cache">Cache mémoire.</param>
    /// <param name="logger">Journal.</param>
    public OdyseeSearchProvider(
        ILibraryManager libraryManager,
        IChannelManager channelManager,
        IUserManager userManager,
        IMemoryCache cache,
        ILogger<OdyseeSearchProvider> logger)
    {
        _libraryManager = libraryManager;
        _channelManager = channelManager;
        _userManager = userManager;
        _cache = cache;
        _lookup = new OdyseeItemLookup(libraryManager);
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Odysee";

    /// <inheritdoc />
    public MetadataPluginType Type => MetadataPluginType.SearchProvider;

    /// <inheritdoc />
    public int Priority => 200; // après SqlSearchProvider (100)

    /// <inheritdoc />
    public bool CanSearch(SearchProviderQuery query) => IsEligible(query, _lookup.ChannelId);

    /// <summary>
    /// Filtre strict : le web lance ~7 requêtes /Items?searchTerm= en parallèle et Android TV ~15 ; on ne répond
    /// qu'aux requêtes susceptibles d'afficher des vidéos de canal (type Jellyfin « Video »).
    /// </summary>
    /// <param name="query">Requête.</param>
    /// <param name="channelId">Id interne du canal.</param>
    /// <returns>Vrai si éligible.</returns>
    public static bool IsEligible(SearchProviderQuery query, Guid channelId)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.UserId is null || query.UserId.Value.Equals(Guid.Empty))
        {
            return false;
        }

        var term = NormalizeTerm(query.SearchTerm);
        if (term is null)
        {
            return false;
        }

        if (query.ParentId is Guid parent && !parent.Equals(Guid.Empty) && !parent.Equals(channelId))
        {
            return false;
        }

        if (query.IncludeItemTypes.Length > 0 && !query.IncludeItemTypes.Contains(BaseItemKind.Video))
        {
            return false;
        }

        if (query.ExcludeItemTypes.Contains(BaseItemKind.Video))
        {
            return false;
        }

        return query.MediaTypes.Length == 0 || query.MediaTypes.Contains(MediaType.Video);
    }

    /// <summary>
    /// Normalise un terme (minuscules, espaces compactés) ; null s'il est trop court.
    /// </summary>
    /// <param name="term">Terme brut.</param>
    /// <returns>Terme normalisé ou null.</returns>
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

    /// <inheritdoc />
    public async Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var term = NormalizeTerm(query.SearchTerm);
        if (term is null || query.UserId is not Guid userId)
        {
            return Array.Empty<SearchResult>();
        }

        var user = _userManager.GetUserById(userId);
        var channel = _channelManager.GetChannel(_lookup.ChannelId.ToString("N", System.Globalization.CultureInfo.InvariantCulture));
        if (user is null || channel is null || !channel.IsVisible(user))
        {
            // SearchManager ne filtre pas les fournisseurs internes : contrôle d'accès à faire ici.
            return Array.Empty<SearchResult>();
        }

        // L0.9 instrumentation (timestamps come from the Jellyfin log line).
        var reqNo = System.Threading.Interlocked.Increment(ref _l0Req);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var types = string.Join(",", query.IncludeItemTypes);
#pragma warning disable CA1848, CA2254
        _logger.LogInformation("L0-SEARCH #{N} start term={Term} types=[{Types}] media=[{Media}] limit={Limit} parent={Parent} alreadyCancelled={Cancelled}", reqNo, term, types, string.Join(",", query.MediaTypes), query.Limit, query.ParentId, cancellationToken.IsCancellationRequested);
        using var reg = cancellationToken.Register(() => _logger.LogInformation("L0-SEARCH #{N} REQUEST TOKEN CANCELLED after {Ms} ms", reqNo, sw.ElapsedMilliseconds));

        Guid[] ids;
        if (_cache.TryGetValue("odysee:searchids:" + term, out Guid[]? cached) && cached is not null)
        {
            ids = cached;
            _logger.LogInformation("L0-SEARCH #{N} served from id cache: {Count}", reqNo, ids.Length);
        }
        else
        {
            // Une seule matérialisation en vol par terme, partagée par les requêtes parallèles.
            var created = false;
            var lazy = _inflight.GetOrAdd(term, t => { created = true; return new Lazy<Task<Guid[]>>(() => MaterializeAsync(t, channel, user)); });
            _logger.LogInformation("L0-SEARCH #{N} inflight {State}", reqNo, created ? "CREATED" : "joined");
            try
            {
                ids = await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
                _cache.Set("odysee:searchids:" + term, ids, OdyseeConstants.ResponseCacheDuration);
            }
            catch (OperationCanceledException)
            {
                _logger.LogInformation("L0-SEARCH #{N} wait aborted by OperationCanceledException after {Ms} ms (SearchManager will swallow it -> empty)", reqNo, sw.ElapsedMilliseconds);
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Recherche Odysee : matérialisation impossible");
                return Array.Empty<SearchResult>();
            }
            finally
            {
                _inflight.TryRemove(new KeyValuePair<string, Lazy<Task<Guid[]>>>(term, lazy));
            }
        }

        var limit = query.Limit is > 0 ? query.Limit.Value : ids.Length;
        _logger.LogInformation("L0-SEARCH #{N} return {Count} ids (limit {Limit}) after {Ms} ms", reqNo, Math.Min(limit, ids.Length), limit, sw.ElapsedMilliseconds);
#pragma warning restore CA1848, CA2254
        return ids.Take(limit).Select((id, index) => new SearchResult(id, MaxScore - (index * 0.01f))).ToList();
    }

    /// <inheritdoc />
    public void Dispose() => _materializeLock.Dispose();

    private async Task<Guid[]> MaterializeAsync(string term, MediaBrowser.Controller.Channels.Channel channel, Jellyfin.Database.Implementations.Entities.User user)
    {
        // Pas de jeton d'annulation de la requête : la tâche est partagée entre requêtes parallèles.
        var msw = System.Diagnostics.Stopwatch.StartNew();
#pragma warning disable CA1848, CA2254
        _logger.LogInformation("L0-SEARCH materialize start term={Term}", term);
        await _materializeLock.WaitAsync().ConfigureAwait(false);
        _logger.LogInformation("L0-SEARCH materialize lock acquired after {Ms} ms", msw.ElapsedMilliseconds);
        try
        {
            using var done = new MaterializeLog(_logger, term, msw);
            var folderExternalId = OdyseeChannel.SearchFolderPrefix + term;
            var folderId = _libraryManager.GetNewItemId("odysee-search:" + term, typeof(Folder));
            if (_libraryManager.GetItemById(folderId) is not Folder folder)
            {
                // Dossier caché : SANS parent (ParentId vide), donc jamais listé dans le canal ni purgé par les deadIds
                // de la racine ; nom neutre (le terme reste dans ExternalId, en base). Visibilité des enfants :
                // BaseItem.IsVisibleStandalone → Channel.IsChannelVisible (par ChannelId), sans chaîne de parents.
                folder = new Folder
                {
                    Id = folderId,
                    Name = "Odysee search",
                    ChannelId = channel.Id,
                    ExternalId = folderExternalId,
                    DateCreated = DateTime.UtcNow,
                    DateModified = DateTime.UtcNow,
                };
                _libraryManager.CreateItem(folder, null);
            }

            var result = await _channelManager.GetChannelItemsInternal(
                new InternalItemsQuery(user)
                {
                    ChannelIds = new[] { channel.Id },
                    ParentId = folder.Id,
                },
                new Progress<double>(),
                CancellationToken.None).ConfigureAwait(false);

            return result.Items
                .Where(i => !i.IsFolder)
                .Select(i => i.Id)
                .ToArray();
        }
        finally
        {
            _materializeLock.Release();
        }
#pragma warning restore CA1848, CA2254
    }

    private sealed class MaterializeLog : IDisposable
    {
        private readonly ILogger _logger;
        private readonly string _term;
        private readonly System.Diagnostics.Stopwatch _sw;

        public MaterializeLog(ILogger logger, string term, System.Diagnostics.Stopwatch sw)
        {
            _logger = logger;
            _term = term;
            _sw = sw;
        }

#pragma warning disable CA1848, CA2254
        public void Dispose() => _logger.LogInformation("L0-SEARCH materialize end term={Term} total {Ms} ms", _term, _sw.ElapsedMilliseconds);
#pragma warning restore CA1848, CA2254
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
