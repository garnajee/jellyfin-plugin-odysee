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
    private readonly IItemIdentityProvider _identity;
    private readonly ILogger<OdyseeSearchProvider> _logger;
    private readonly ConcurrentDictionary<string, Lazy<Task<Guid[]>>> _inflight = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _materializeLock = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeSearchProvider"/> class.
    /// </summary>
    /// <param name="libraryManager">Bibliothèque.</param>
    /// <param name="channelManager">Canaux.</param>
    /// <param name="userManager">Utilisateurs.</param>
    /// <param name="cache">Cache mémoire.</param>
    /// <param name="identity">Identité des éléments (recherche muette sans clé d'identité).</param>
    /// <param name="logger">Journal.</param>
    public OdyseeSearchProvider(
        ILibraryManager libraryManager,
        IChannelManager channelManager,
        IUserManager userManager,
        IMemoryCache cache,
        IItemIdentityProvider identity,
        ILogger<OdyseeSearchProvider> logger)
    {
        _identity = identity;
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
    public bool CanSearch(SearchProviderQuery query) => _identity.IsAvailable && IsEligible(query, _lookup.ChannelId);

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

        Guid[] ids;
        if (_cache.TryGetValue("odysee:searchids:" + term, out Guid[]? cached) && cached is not null)
        {
            ids = cached;
        }
        else
        {
            // Une seule matérialisation en vol par terme, partagée par les requêtes parallèles.
            var lazy = _inflight.GetOrAdd(term, t => new Lazy<Task<Guid[]>>(() => MaterializeAsync(t, channel, user)));
            try
            {
                ids = await lazy.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
                _cache.Set("odysee:searchids:" + term, ids, OdyseeConstants.ResponseCacheDuration);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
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
        return ids.Take(limit).Select((id, index) => new SearchResult(id, MaxScore - (index * 0.01f))).ToList();
    }

    /// <inheritdoc />
    public void Dispose() => _materializeLock.Dispose();

    private async Task<Guid[]> MaterializeAsync(string term, MediaBrowser.Controller.Channels.Channel channel, Jellyfin.Database.Implementations.Entities.User user)
    {
        // Pas de jeton d'annulation de la requête : la tâche est partagée entre requêtes parallèles.
        await _materializeLock.WaitAsync().ConfigureAwait(false);
        try
        {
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
    }

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
