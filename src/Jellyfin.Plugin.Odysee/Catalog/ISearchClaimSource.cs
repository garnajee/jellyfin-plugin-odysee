using System.Collections.Generic;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Source des claims du dossier « Recherche » d'un canal privé (dépendance du canal vers la recherche, sans dépendance
/// vers l'hôte).
/// </summary>
public interface ISearchClaimSource
{
    /// <summary>Claims des recherches vivantes du propriétaire d'un emplacement, la plus récente d'abord, sans doublon.</summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>Les claims (vide après un redémarrage).</returns>
    IReadOnlyList<CatalogEntry> ClaimsForSlot(int slot);

    /// <summary>Chaînes trouvées par les recherches vivantes d'un emplacement, la plus récente d'abord, sans doublon.</summary>
    /// <param name="slot">Emplacement.</param>
    /// <returns>Les chaînes (vide après un redémarrage).</returns>
    IReadOnlyList<ChannelCandidate> ChannelsForSlot(int slot);

    /// <summary>Oublie les recherches d'un emplacement (purge à la libération).</summary>
    /// <param name="slot">Emplacement.</param>
    void ForgetSlot(int slot);
}
