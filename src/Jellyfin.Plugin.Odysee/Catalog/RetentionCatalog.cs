using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Contenu du dossier <c>retention</c> (ADR-002 §3 point 3) : les claims du registre qui ne sont pas en base, ou qui
/// sont déjà enfants de ce dossier. Un élément encore présent dans « Tendances » ou une recherche n'est jamais « volé »
/// (aucune bascule de parent). Hydratation par <c>claim_search</c> avec <c>claim_ids</c>, sans appel de flux.
/// </summary>
public sealed class RetentionCatalog
{
    /// <summary>Nom logique du dossier (entre dans son Id : ne jamais le changer).</summary>
    public const string FolderName = "retention";

    private readonly RetentionRegistry _registry;
    private readonly IRetentionHost _host;
    private readonly IItemIdentityProvider _identity;
    private readonly FolderCatalog _catalog;

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionCatalog"/> class.
    /// </summary>
    /// <param name="registry">Registre de conservation.</param>
    /// <param name="host">Opérations de l'hôte.</param>
    /// <param name="identity">Identité des éléments.</param>
    /// <param name="catalog">Hydratation des claims.</param>
    public RetentionCatalog(RetentionRegistry registry, IRetentionHost host, IItemIdentityProvider identity, FolderCatalog catalog)
    {
        _registry = registry;
        _host = host;
        _identity = identity;
        _catalog = catalog;
    }

    /// <summary>
    /// Entrées du dossier de conservation.
    /// </summary>
    /// <param name="cancellationToken">Annulation.</param>
    /// <returns>Les claims à matérialiser sous le dossier.</returns>
    public async Task<IReadOnlyList<CatalogEntry>> GetEntriesAsync(CancellationToken cancellationToken)
    {
        var folderId = _identity.GetFolderId(FolderName);
        var wanted = new List<string>();
        foreach (var claimId in _registry.Claims)
        {
            var presence = _host.GetPresence(_host.GetVideoId(_identity.GetItemExternalId(claimId)));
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
