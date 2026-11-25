using System.Collections.Generic;

namespace Jellyfin.Plugin.Odysee.Diagnostics;

/// <summary>State of the private channel slots, without any user data (administration page).</summary>
/// <param name="Capacity">Configured capacity (new assignments).</param>
/// <param name="Registered">Registered channels (upper bound).</param>
/// <param name="Assigned">Assigned slots.</param>
/// <param name="Purging">Released slots awaiting purge.</param>
/// <param name="Available">Slot key loaded.</param>
/// <param name="AssignedSlots">Indexes of the assigned slots (no user Id or name).</param>
public sealed record PrivateChannelStatus(int Capacity, int Registered, int Assigned, int Purging, bool Available, IReadOnlyList<int>? AssignedSlots = null);

/// <summary>Source of the private channel slots state.</summary>
public interface IPrivateChannelStatus
{
    /// <summary>Current state.</summary>
    /// <returns>The state.</returns>
    PrivateChannelStatus GetStatus();

    /// <summary>
    /// Releases an assigned slot (administration action): it goes into purge, and its occupant will get a fresh
    /// channel on their next request if a slot is free.
    /// </summary>
    /// <param name="slot">Slot index (shown by the statistics).</param>
    /// <returns>True if the slot was assigned.</returns>
    bool ReleaseSlot(int slot);

    /// <summary>
    /// Indicates whether a user holds a private channel slot (administration only; true even if the plugin is disabled
    /// for them and the release is pending).
    /// </summary>
    /// <param name="userId">User.</param>
    /// <returns>True if a slot is assigned.</returns>
    bool HasSlot(System.Guid userId);

    /// <summary>
    /// Releases the slot of a user (plugin disabled for them, v0.3.0): it awaits its purge (channel, history playlist,
    /// registries).
    /// </summary>
    /// <param name="userId">User.</param>
    /// <returns>True if a slot was released.</returns>
    bool ReleaseUser(System.Guid userId);
}
