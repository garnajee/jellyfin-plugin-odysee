using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions;

/// <summary>
/// Recherche plein texte (lighthouse, api-inventory §2.1). Ne renvoie que des identifiants de claims : l'hydratation
/// passe par <see cref="IOdyseeCatalogApi"/>, puis par la garde.
/// </summary>
public interface IOdyseeTextSearchApi
{
    /// <summary>
    /// Recherche un terme.
    /// </summary>
    /// <param name="term">Terme (jamais journalisé en clair).</param>
    /// <param name="from">Décalage.</param>
    /// <param name="size">Taille de page.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Identifiants de claims, dans l'ordre de pertinence.</returns>
    Task<IReadOnlyList<string>> SearchAsync(string term, int from, int size, CancellationToken cancellationToken);
}
