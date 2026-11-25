using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;

namespace Jellyfin.Plugin.Odysee.Search;

/// <summary>
/// Host operations needed by the search, all through official APIs. Results live in the
/// "Search" folder of the user's private channel (ADR-002 §7, §9): no more parentless folders.
/// </summary>
public interface ISearchHost
{
    /// <summary>Private channel slot of a user (assigned if needed).</summary>
    /// <param name="userId">Authenticated user.</param>
    /// <returns>The slot, or null (pool full).</returns>
    int? SlotOf(Guid userId);

    /// <summary>Current scope of a slot.</summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The scope, or null if it is not assigned.</returns>
    string? ScopeOf(int slot);

    /// <summary>Jellyfin Id of a slot's video for an external Id.</summary>
    /// <param name="slot">Slot.</param>
    /// <param name="externalId">External Id.</param>
    /// <returns>The Id.</returns>
    Guid GetVideoId(int slot, string externalId);

    /// <summary>Jellyfin Id of the "Search" folder of an assigned slot (empty otherwise).</summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The Id.</returns>
    Guid GetSearchFolderId(int slot);

    /// <summary>Presence of an item in the database.</summary>
    /// <param name="itemId">Jellyfin Id.</param>
    /// <returns>The presence.</returns>
    ItemPresence GetPresence(Guid itemId);

    /// <summary>Lists a slot's "Search" folder through the channel manager.</summary>
    /// <param name="slot">Slot.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The Ids of the folder's videos.</returns>
    Task<IReadOnlyList<Guid>> ListSearchFolderAsync(int slot, CancellationToken cancellationToken);

    /// <summary>Refreshes a created item (metadata and image providers), so that it becomes visible.</summary>
    /// <param name="itemId">Jellyfin Id.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
    Task RefreshAsync(Guid itemId, CancellationToken cancellationToken);

    /// <summary>The user has a visible private channel and the classification is allowed.</summary>
    /// <param name="userId">User.</param>
    /// <returns>True if access.</returns>
    bool IsVisibleTo(Guid userId);
}
