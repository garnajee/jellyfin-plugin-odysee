using System.Collections.Generic;

namespace Jellyfin.Plugin.Odysee.Diagnostics;

/// <summary>État des emplacements de canaux privés, sans aucune donnée d'utilisateur (page d'administration).</summary>
/// <param name="Capacity">Capacité configurée (nouvelles affectations).</param>
/// <param name="Registered">Canaux enregistrés (borne haute).</param>
/// <param name="Assigned">Emplacements affectés.</param>
/// <param name="Purging">Emplacements libérés en attente de purge.</param>
/// <param name="Available">Clé des emplacements chargée.</param>
/// <param name="AssignedSlots">Index des emplacements affectés (aucun Id ni nom d'utilisateur).</param>
public sealed record PrivateChannelStatus(int Capacity, int Registered, int Assigned, int Purging, bool Available, IReadOnlyList<int>? AssignedSlots = null);

/// <summary>Source de l'état des emplacements de canaux privés.</summary>
public interface IPrivateChannelStatus
{
    /// <summary>État courant.</summary>
    /// <returns>L'état.</returns>
    PrivateChannelStatus GetStatus();

    /// <summary>
    /// Libère un emplacement affecté (action d'administration) : il passe en purge, son occupant recevra un canal
    /// neuf à sa prochaine requête si un emplacement est libre.
    /// </summary>
    /// <param name="slot">Index de l'emplacement (affiché par les statistiques).</param>
    /// <returns>Vrai si l'emplacement était affecté.</returns>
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
