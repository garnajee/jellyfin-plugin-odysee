// Fournisseur de recherche interne (fusionné avec SqlSearchProvider par SearchManager v12.4 L78-121, L266-297).
// Découverte : ApplicationHost.FindParts → GetExports<ISearchProvider>() (v12.4 L748), injection par constructeur :
// l'instance ne porte AUCUN état ; tout vit dans des singletons enregistrés par PluginServiceRegistrator. Aucun
// paramètre ne dépend, même indirectement, de IChannelManager (ADR-002 §7, constat de démarrage du 2026-11-23).
using System;
using System.Collections.Generic;
using System.Linq;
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
/// Recherche Odysee (lighthouse) exposée dans la recherche globale de Jellyfin (ADR-002 §7 et §8).
/// </summary>
public sealed partial class OdyseeSearchProvider : IInternalSearchProvider
{
    /// <summary>Attente maximale d'une recherche (ADR-002 §8) : couvre la création et le rafraîchissement des éléments.</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(6);

    /// <summary>Score maximal : modéré pour ne pas écraser les correspondances locales (SQL : 100/80/75/50).</summary>
    internal const float MaxScore = 40f;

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
    /// <param name="store">Dossiers de recherche en mémoire.</param>
    /// <param name="materializer">Matérialisation.</param>
    /// <param name="host">Opérations de l'hôte.</param>
    /// <param name="principal">Identité de la requête.</param>
    /// <param name="identity">Identité des éléments (recherche muette sans clé d'identité).</param>
    /// <param name="lookup">Id du canal.</param>
    /// <param name="metrics">Compteurs.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="time">Horloge.</param>
    /// <param name="settings">Réglages (interrupteur général).</param>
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

    /// <inheritdoc />
    public string Name => "Odysee";

    /// <inheritdoc />
    public MetadataPluginType Type => MetadataPluginType.SearchProvider;

    /// <inheritdoc />
    public int Priority => 200; // après SqlSearchProvider (100)

    /// <inheritdoc />
    /// <remarks>
    /// Préfixe obligatoire (v0.2.0 étape B) : sans <c>ody:</c> (réglable), faux, donc aucun appel Odysee ni élément
    /// créé ; la recherche SQL de l'hôte reste seule. Compteur <see cref="PluginCounter.SearchPrefixMiss"/>.
    /// </remarks>
    public bool CanSearch(SearchProviderQuery query)
    {
        if (!IsActive || !_identity.IsAvailable || query is null)
        {
            return false;
        }

        if (StripPrefix(query.SearchTerm, Prefix) is null)
        {
            if (!string.IsNullOrWhiteSpace(query.SearchTerm))
            {
                _metrics.Increment(PluginCounter.SearchPrefixMiss);
            }

            return false;
        }

        return IsEligible(query, _lookup.IsOdyseeChannel, Prefix);
    }

    /// <summary>
    /// Retire le préfixe de recherche Odysee d'un terme : insensible à la casse, espaces tolérés avant, dans et après le
    /// préfixe (<c>ody:linux</c>, <c>  ODY : linux</c>).
    /// </summary>
    /// <param name="term">Terme brut.</param>
    /// <param name="prefix">Préfixe (<c>ody:</c> par défaut).</param>
    /// <returns>Le terme sans le préfixe (espaces de bord retirés), ou null si le terme ne commence pas par le préfixe.</returns>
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
    /// Filtre strict : le web lance ~7 requêtes /Items?searchTerm= en parallèle et Android TV ~15 ; on ne répond
    /// qu'aux requêtes susceptibles d'afficher des vidéos de canal (type Jellyfin « Video »).
    /// </summary>
    /// <param name="query">Requête.</param>
    /// <param name="isOdyseeChannel">Indique si un Id est celui d'un canal privé du plugin.</param>
    /// <returns>Vrai si éligible.</returns>
    public static bool IsEligible(SearchProviderQuery query, Func<Guid, bool> isOdyseeChannel)
        => IsEligible(query, isOdyseeChannel, ConfigurationValidator.DefaultSearchPrefix);

    /// <summary>
    /// Filtre strict avec préfixe : le terme doit commencer par <paramref name="prefix"/>, et ce qui suit compter au moins
    /// 3 caractères.
    /// </summary>
    /// <param name="query">Requête.</param>
    /// <param name="isOdyseeChannel">Indique si un Id est celui d'un canal privé du plugin.</param>
    /// <param name="prefix">Préfixe de recherche Odysee.</param>
    /// <returns>Vrai si éligible.</returns>
    public static bool IsEligible(SearchProviderQuery query, Func<Guid, bool> isOdyseeChannel, string prefix)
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

        if (query.ParentId is Guid parent && !parent.Equals(Guid.Empty) && !isOdyseeChannel(parent))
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

    /// <summary>
    /// Terme de recherche conservé tel que saisi (casse d'origine, espaces compactés) : les URL et les Id de claim
    /// y sont analysés avant toute mise en minuscules.
    /// </summary>
    /// <param name="term">Terme brut.</param>
    /// <returns>Le terme, ou null.</returns>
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
    /// Ne lève JAMAIS, annulation comprise (RS-M4) : SearchManager journalise toute exception en Warning AVEC le terme
    /// (<c>SearchManager.cs</c> L319-323). Rend la liste partielle disponible à l'échéance ou à l'annulation.
    /// </remarks>
    public async Task<IReadOnlyList<SearchResult>> SearchAsync(SearchProviderQuery query, CancellationToken cancellationToken)
    {
        SearchEntry? entry = null;
        try
        {
            // Préfixe revérifié ici (SearchManager appelle CanSearch d'abord) : sans lui, ni quota, ni entrée, ni appel.
            var stripped = query is null ? null : StripPrefix(query.SearchTerm, Prefix);
            if (query is null || NormalizeTerm(stripped) is not { } term || LookupTerm(stripped) is not { } lookup || query.UserId is not Guid requested || requested == Guid.Empty || !IsActive || !_identity.IsAvailable)
            {
                return Array.Empty<SearchResult>();
            }

            // RS-M5 : identité lue dans le principal seul. userId de requête différent, clé API ou aucun contexte : anonyme.
            var principal = _principal.Resolve(out var reason);
            var effective = principal is Guid p && p == requested ? p : Guid.Empty;
            if (principal is not null && effective == Guid.Empty)
            {
                reason = "userId différent";
            }

            _logger.LogDebug("Recherche Odysee : identité de recherche : {Identity} (raison : {Reason})", effective == Guid.Empty ? "anonyme" : "session", reason);

            // Contrôle d'accès (SearchManager ne filtre pas les fournisseurs internes) : toutes les identités en jeu.
            if (!_host.IsVisibleTo(requested) || (principal is Guid other && other != requested && !_host.IsVisibleTo(other)))
            {
                return Array.Empty<SearchResult>();
            }

            // Les résultats vivent dans le canal privé de l'utilisateur (ADR-002 §9) : identité de session obligatoire
            // (plus de recherche anonyme), emplacement obligatoire (pool plein : aucun résultat).
            if (effective == Guid.Empty || _host.SlotOf(effective) is not { } slot)
            {
                return Array.Empty<SearchResult>();
            }

            var acquisition = _store.Acquire(effective, term, lookup, slot);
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
                // L'entrée « en vol » n'est jamais retirée ici : seule la matérialisation la termine.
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
            // Jamais l'exception (elle peut porter le terme) : type et empreinte seulement.
            _logger.LogDebug("Recherche Odysee : erreur ({Type}) [{Fingerprint}]", ex.GetType().Name, entry?.Fingerprint[..8]);
            return entry is null ? Array.Empty<SearchResult>() : Build(entry, query?.Limit);
        }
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
