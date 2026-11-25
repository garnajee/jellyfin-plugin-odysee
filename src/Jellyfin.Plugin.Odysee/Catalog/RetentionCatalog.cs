using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Contenu du dossier « Conservées » d'un canal privé (ADR-002 §3 point 3, §9) : les claims du registre de l'emplacement
/// qui ne sont pas en base, ou qui sont déjà enfants de ce dossier. Un élément encore présent dans « Tendances » ou la
/// recherche n'est jamais « volé » (aucune bascule de parent). Hydratation par <c>claim_search</c> avec
/// <c>claim_ids</c>, sans appel de flux.
/// </summary>
public sealed class RetentionCatalog
{
    private readonly RetentionRegistries _registries;
    private readonly IRetentionHost _host;
    private readonly IItemIdentityProvider _identity;
    private readonly FolderCatalog _catalog;

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionCatalog"/> class.
    /// </summary>
    /// <param name="registries">Registres de conservation.</param>
    /// <param name="host">Opérations de l'hôte.</param>
    /// <param name="identity">Identité des éléments.</param>
    /// <param name="catalog">Hydratation des claims.</param>
    public RetentionCatalog(RetentionRegistries registries, IRetentionHost host, IItemIdentityProvider identity, FolderCatalog catalog)
    {
        _registries = registries;
        _host = host;
        _identity = identity;
        _catalog = catalog;
    }

    /// <summary>
    /// Entrées du dossier « Conservées » d'un emplacement.
    /// </summary>
    /// <param name="slot">Emplacement.</param>
    /// <param name="scope">Portée courante de l'emplacement.</param>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Les claims à matérialiser sous le dossier.</returns>
    public async Task<IReadOnlyList<CatalogEntry>> GetEntriesAsync(int slot, string scope, CancellationToken cancellationToken)
    {
        var folderId = _host.GetKeptFolderId(slot);
        var wanted = new List<string>();
        foreach (var claimId in _registries.For(slot).Claims)
        {
            var presence = _host.GetPresence(_host.GetVideoId(slot, _identity.GetSlotItemExternalId(scope, claimId)));
            if (!presence.Exists || presence.ParentId == folderId)
            {
                wanted.Add(claimId);
            }
        }

        return wanted.Count == 0
            ? Array.Empty<CatalogEntry>()
            : (await _catalog.GetByIdsAsync(wanted, cancellationToken).ConfigureAwait(false)).ToList();
    }
}
