using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions;

/// <summary>
/// Full-text search (lighthouse, api-inventory §2.1). Only returns claim identifiers: hydration
/// goes through <see cref="IOdyseeCatalogApi"/>, then through the guard.
/// </summary>
public interface IOdyseeTextSearchApi
{
    /// <summary>
    /// Searches for a term.
    /// </summary>
    /// <param name="term">Term (never logged in clear).</param>
    /// <param name="from">Offset.</param>
    /// <param name="size">Page size.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Claim identifiers, in relevance order.</returns>
    Task<IReadOnlyList<string>> SearchAsync(string term, int from, int size, CancellationToken cancellationToken);
}
