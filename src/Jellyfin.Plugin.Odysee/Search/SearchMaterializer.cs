using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>
/// Matérialisation d'une recherche (ADR-002 §7 et §8) : lighthouse + hydratation + garde (via <see cref="FolderCatalog"/>),
/// création des éléments absents par le gestionnaire de canaux, rafraîchissement de chaque élément créé, puis publication
/// incrémentale des Id. Tourne en arrière-plan sans jeton d'annulation de requête ; c'est elle, et elle seule, qui
/// termine l'entrée « en vol ». Aucun appel de flux ni RSS.
/// </summary>
public sealed class SearchMaterializer
{
    private const int RefreshParallelism = 4;

    private readonly FolderCatalog _catalog;
    private readonly ISearchHost _host;
    private readonly IItemIdentityProvider _identity;
    private readonly PluginMetrics _metrics;
    private readonly ILogger<SearchMaterializer> _logger;
    private readonly ChannelCatalog? _channels;
    private readonly CreatorFolders? _creators;

    /// <summary>
    /// Initializes a new instance of the <see cref="SearchMaterializer"/> class.
    /// </summary>
    /// <param name="catalog">Catalogue.</param>
    /// <param name="host">Opérations de l'hôte.</param>
    /// <param name="identity">Identité des éléments.</param>
    /// <param name="metrics">Compteurs.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="channels">Recherche de chaînes (null : vidéos seulement).</param>
    /// <param name="creators">Registre des chaînes des emplacements (null : chaînes non enregistrées).</param>
    public SearchMaterializer(FolderCatalog catalog, ISearchHost host, IItemIdentityProvider identity, PluginMetrics metrics, ILogger<SearchMaterializer> logger, ChannelCatalog? channels = null, CreatorFolders? creators = null)
    {
        _channels = channels;
        _creators = creators;
        _catalog = catalog;
        _host = host;
        _identity = identity;
        _metrics = metrics;
        _logger = logger;
    }

    /// <summary>Lance la matérialisation en arrière-plan ; ne lève jamais.</summary>
    /// <param name="entry">Dossier.</param>
    public void Start(SearchEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _ = Task.Run(() => RunAsync(entry));
    }

    internal async Task RunAsync(SearchEntry entry)
    {
        try
        {
            // Pas de jeton de requête : le travail profite aux appels suivants ; les délais Odysee bornent la durée.
            var scope = _host.ScopeOf(entry.Slot) ?? throw new InvalidOperationException("Emplacement non affecté.");

            // Chaînes (lighthouse claimType=channel) en parallèle des vidéos ; leur échec n'affecte pas les vidéos.
            var channelSearch = SearchChannelsAsync(entry);
            var claims = await _catalog.SearchAsync(entry.Term, entry.TermKey, OdyseeConstants.FolderItemCount, CancellationToken.None).ConfigureAwait(false);
            var kept = new List<CatalogEntry>(claims.Count);
            var ranks = new Dictionary<Guid, int>();
            var rank = 0;
            var searchFolder = _host.GetSearchFolderId(entry.Slot);
            foreach (var claim in claims)
            {
                var id = _host.GetVideoId(entry.Slot, _identity.GetSlotItemExternalId(scope, claim.Claim.ClaimId!));
                var presence = _host.GetPresence(id);
                if (presence.Exists)
                {
                    // Déjà dans le canal privé de l'utilisateur (l'Id dépend de l'emplacement) : rendu tel quel,
                    // disponible immédiatement. Déjà sous « Recherche » (recherche antérieure) : gardé dans cette
                    // entrée, pour ne pas être purgé à l'expiration de l'autre.
                    entry.Publish(rank, id);
                    if (presence.ParentId == searchFolder)
                    {
                        kept.Add(claim);
                    }
                }
                else
                {
                    kept.Add(claim);
                    ranks[id] = rank;
                }

                rank++;
            }

            entry.Claims = kept;
            var found = await channelSearch.ConfigureAwait(false);
            entry.Channels = found;
            if (ranks.Count > 0 || found.Count > 0)
            {
                // Le listage change l'époque de cache de l'emplacement : « Chaînes trouvées » sera relu à l'affichage.
                var created = await _host.ListSearchFolderAsync(entry.Slot, CancellationToken.None).ConfigureAwait(false);
                await Parallel.ForEachAsync(
                    created.Where(ranks.ContainsKey),
                    new ParallelOptions { MaxDegreeOfParallelism = RefreshParallelism, CancellationToken = CancellationToken.None },
                    async (id, ct) =>
                    {
                        try
                        {
                            await _host.RefreshAsync(id, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogDebug("Rafraîchissement d'un élément de recherche impossible ({Type}) [{Fingerprint}]", ex.GetType().Name, Short(entry));
                        }

                        entry.Publish(ranks[id], id);
                    }).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Jamais l'exception elle-même : les erreurs des clients Odysee peuvent porter l'URL, donc le terme.
            _metrics.Increment(PluginCounter.SearchMaterializationFailures);
            _logger.LogWarning("Matérialisation de recherche en échec ({Type}) [{Fingerprint}]", ex.GetType().Name, Short(entry));
        }
        finally
        {
            entry.Done.TrySetResult();
        }
    }

    private async Task<IReadOnlyList<ChannelCandidate>> SearchChannelsAsync(SearchEntry entry)
    {
        if (_channels is null)
        {
            return Array.Empty<ChannelCandidate>();
        }

        try
        {
            var found = await _channels.SearchAsync(entry.Term, entry.TermKey, CancellationToken.None).ConfigureAwait(false);
            if (found.Count > 0 && _creators is not null)
            {
                _creators.ObserveChannels(entry.Slot, found);
                await _creators.FlushAsync(entry.Slot, CancellationToken.None).ConfigureAwait(false);
            }

            for (var i = 0; i < found.Count; i++)
            {
                _metrics.Increment(PluginCounter.SearchChannelsFound);
            }

            return found;
        }
        catch (Exception ex)
        {
            // Jamais l'exception elle-même (elle peut porter le terme).
            _logger.LogDebug("Recherche de chaînes impossible ({Type}) [{Fingerprint}]", ex.GetType().Name, Short(entry));
            return Array.Empty<ChannelCandidate>();
        }
    }

    private static string Short(SearchEntry entry) => entry.Fingerprint[..8];
}
