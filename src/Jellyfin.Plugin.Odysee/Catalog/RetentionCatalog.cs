using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Content of the "Kept" folder of a private channel (ADR-002 §3 point 3, §9): the claims of the slot's registry
/// that are not in the database, or that are already children of this folder. An item still present in "Trending" or in
/// the search is never "stolen" (no parent switch). Hydration by <c>claim_search</c> with
/// <c>claim_ids</c>, without a stream call.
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
    /// <param name="registries">Retention registries.</param>
    /// <param name="host">Host operations.</param>
    /// <param name="identity">Item identity.</param>
    /// <param name="catalog">Claim hydration.</param>
    public RetentionCatalog(RetentionRegistries registries, IRetentionHost host, IItemIdentityProvider identity, FolderCatalog catalog)
    {
        _registries = registries;
        _host = host;
        _identity = identity;
        _catalog = catalog;
    }

    /// <summary>
    /// Entries of the "Kept" folder of a slot.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="scope">Current scope of the slot.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The claims to materialize under the folder.</returns>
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
