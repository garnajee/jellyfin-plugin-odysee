using System.Collections.Generic;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Source of the claims of the "Search" folder of a private channel (dependency of the channel on the search, without a
/// dependency on the host).
/// </summary>
public interface ISearchClaimSource
{
    /// <summary>Claims of the live searches of the owner of a slot, most recent first, without duplicates.</summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The claims (empty after a restart).</returns>
    IReadOnlyList<CatalogEntry> ClaimsForSlot(int slot);

    /// <summary>Channels found by the live searches of a slot, most recent first, without duplicates.</summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The channels (empty after a restart).</returns>
    IReadOnlyList<ChannelCandidate> ChannelsForSlot(int slot);

    /// <summary>Forgets the searches of a slot (purge on release).</summary>
    /// <param name="slot">Slot.</param>
    void ForgetSlot(int slot);
}
