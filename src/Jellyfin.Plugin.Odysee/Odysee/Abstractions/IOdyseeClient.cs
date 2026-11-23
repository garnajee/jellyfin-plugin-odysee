// PROTOTYPE phase 0 : interface monolithique, scindée au lot L3 en IOdyseeCatalogApi, IOdyseeTextSearchApi et
// IOdyseeStreamLocator (ADR-001 §2).
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions;

/// <summary>
/// Abstraction remplaçable des API Odysee (non documentées comme API tierce stable).
/// </summary>
public interface IOdyseeClient
{
    /// <summary>Tendances, gratuites et lisibles uniquement (filtrées par <see cref="ClaimAccessGuard"/>).</summary>
    /// <param name="count">Nombre maximal d'éléments.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les claims.</returns>
    Task<IReadOnlyList<OdyseeClaim>> GetTrendingAsync(int count, CancellationToken cancellationToken);

    /// <summary>Publications récentes, gratuites et lisibles uniquement.</summary>
    /// <param name="count">Nombre maximal d'éléments.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les claims.</returns>
    Task<IReadOnlyList<OdyseeClaim>> GetRecentAsync(int count, CancellationToken cancellationToken);

    /// <summary>Recherche lighthouse puis enrichissement par claim_search ; gratuits et lisibles uniquement.</summary>
    /// <param name="term">Terme.</param>
    /// <param name="count">Nombre maximal d'éléments.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les claims, dans l'ordre de pertinence lighthouse.</returns>
    Task<IReadOnlyList<OdyseeClaim>> SearchAsync(string term, int count, CancellationToken cancellationToken);

    /// <summary>Résout une URL lbry:// (méthode SDK <c>resolve</c>).</summary>
    /// <param name="lbryUrl">URL lbry://.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Le claim ou null s'il est introuvable.</returns>
    Task<OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken);

    /// <summary>
    /// Récupère un claim par identifiant (claim_search claim_ids), SANS filtre : la garde est appliquée par l'appelant.
    /// </summary>
    /// <param name="claimId">Identifiant.</param>
    /// <param name="maxAge">Âge maximal accepté de la réponse en cache.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Le claim ou null.</returns>
    Task<OdyseeClaim?> GetClaimByIdAsync(string claimId, TimeSpan maxAge, CancellationToken cancellationToken);
}
