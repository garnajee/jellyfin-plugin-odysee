using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions;

/// <summary>
/// Full-text search of CHANNELS (lighthouse <c>claimType=channel</c>, api-inventory §2.1; tested on 2026-11-24:
/// array <c>{channel_claim_id: null, claimId, name: "@..."}</c>). Read-only.
/// </summary>
public interface IOdyseeChannelSearchApi
{
    /// <summary>
    /// Searches channels.
    /// </summary>
    /// <param name="term">Term (never logged).</param>
    /// <param name="from">Offset.</param>
    /// <param name="size">Page size.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The valid channel claim_ids, in relevance order, without duplicates.</returns>
    Task<IReadOnlyList<string>> SearchChannelsAsync(string term, int from, int size, CancellationToken cancellationToken);
}
