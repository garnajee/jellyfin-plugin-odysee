using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions;

/// <summary>Order of a claim search.</summary>
public enum ClaimOrder
{
    /// <summary>Trending (<c>order_by ["trending_group","trending_mixed"]</c>, api-inventory §2.2).</summary>
    Trending,

    /// <summary>Most recent (<c>order_by ["release_time"]</c> + <c>release_time "&lt;now"</c>).</summary>
    Recent,

    /// <summary>Order of the requested identifiers (hydration by <c>claim_ids</c>).</summary>
    AsRequested,
}

/// <summary>
/// Neutral catalog query, translated into <c>claim_search</c> parameters by the implementation (batch L3).
/// </summary>
public sealed class ClaimQuery
{
    /// <summary>Gets the order.</summary>
    public ClaimOrder Order { get; init; } = ClaimOrder.Trending;

    /// <summary>Gets the claim identifiers to hydrate (empty = no filter).</summary>
    public IReadOnlyList<string> ClaimIds { get; init; } = [];

    /// <summary>Gets the channel identifiers (empty = no filter).</summary>
    public IReadOnlyList<string> ChannelIds { get; init; } = [];

    /// <summary>Gets the maximum number of claims requested.</summary>
    public int PageSize { get; init; } = 20;

    /// <summary>
    /// Gets a value indicating whether only free and public content is requested on the Odysee side
    /// (<c>fee_amount "&lt;=0"</c>, <c>not_tags</c>). The guard is still applied to every received claim.
    /// </summary>
    public bool FreeOnly { get; init; } = true;
}

/// <summary>
/// Odysee catalog (SDK proxy: <c>claim_search</c>, <c>resolve</c>; api-inventory §2.2 and §3). Read-only.
/// The returned claims are RAW: the guard is applied by the caller.
/// </summary>
public interface IOdyseeCatalogApi
{
    /// <summary>
    /// Searches claims.
    /// </summary>
    /// <param name="query">Query.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The claims, not filtered by the guard.</returns>
    Task<IReadOnlyList<OdyseeClaim>> SearchClaimsAsync(ClaimQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Resolves a <c>lbry://</c> URL.
    /// </summary>
    /// <param name="lbryUrl">URL.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The claim, or null if not found.</returns>
    Task<OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken);
}
