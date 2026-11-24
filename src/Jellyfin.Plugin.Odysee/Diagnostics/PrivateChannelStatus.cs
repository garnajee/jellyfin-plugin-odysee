namespace Jellyfin.Plugin.Odysee.Diagnostics;

/// <summary>État des emplacements de canaux privés, sans aucune donnée d'utilisateur (page d'administration).</summary>
/// <param name="Capacity">Capacité configurée (nouvelles affectations).</param>
/// <param name="Registered">Canaux enregistrés (borne haute).</param>
/// <param name="Assigned">Emplacements affectés.</param>
/// <param name="Purging">Emplacements libérés en attente de purge.</param>
/// <param name="Available">Clé des emplacements chargée.</param>
public sealed record PrivateChannelStatus(int Capacity, int Registered, int Assigned, int Purging, bool Available);

/// <summary>Source de l'état des emplacements de canaux privés.</summary>
public interface IPrivateChannelStatus
{
    /// <summary>État courant.</summary>
    /// <returns>L'état.</returns>
    PrivateChannelStatus GetStatus();
}
