using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions;

/// <summary>
/// Recherche plein texte de CHAÎNES (lighthouse <c>claimType=channel</c>, api-inventory §2.1 ; testé le 2026-11-24 :
/// tableau <c>{channel_claim_id: null, claimId, name: "@…"}</c>). Lecture seule.
/// </summary>
public interface IOdyseeChannelSearchApi
{
    /// <summary>
    /// Recherche des chaînes.
    /// </summary>
    /// <param name="term">Terme (jamais journalisé).</param>
    /// <param name="from">Décalage.</param>
    /// <param name="size">Taille de page.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les claim_id de chaînes valides, dans l'ordre de pertinence, sans doublon.</returns>
    Task<IReadOnlyList<string>> SearchChannelsAsync(string term, int from, int size, CancellationToken cancellationToken);
}
