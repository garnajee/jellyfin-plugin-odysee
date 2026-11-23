using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions;

/// <summary>Ordre d'une recherche de claims.</summary>
public enum ClaimOrder
{
    /// <summary>Tendances (<c>order_by ["trending_group","trending_mixed"]</c>, api-inventory §2.2).</summary>
    Trending,

    /// <summary>Plus récents (<c>order_by ["release_time"]</c> + <c>release_time "&lt;now"</c>).</summary>
    Recent,

    /// <summary>Ordre des identifiants demandés (hydratation par <c>claim_ids</c>).</summary>
    AsRequested,
}

/// <summary>
/// Requête neutre de catalogue, traduite en paramètres <c>claim_search</c> par l'implémentation (lot L3).
/// </summary>
public sealed class ClaimQuery
{
    /// <summary>Gets l'ordre.</summary>
    public ClaimOrder Order { get; init; } = ClaimOrder.Trending;

    /// <summary>Gets les identifiants de claims à hydrater (vide = pas de filtre).</summary>
    public IReadOnlyList<string> ClaimIds { get; init; } = [];

    /// <summary>Gets les identifiants de chaînes (vide = pas de filtre).</summary>
    public IReadOnlyList<string> ChannelIds { get; init; } = [];

    /// <summary>Gets le nombre maximal de claims demandés.</summary>
    public int PageSize { get; init; } = 20;

    /// <summary>
    /// Gets a value indicating whether seuls les contenus gratuits et publics sont demandés côté Odysee
    /// (<c>fee_amount "&lt;=0"</c>, <c>not_tags</c>). La garde reste appliquée à chaque claim reçu.
    /// </summary>
    public bool FreeOnly { get; init; } = true;
}

/// <summary>
/// Catalogue Odysee (proxy SDK : <c>claim_search</c>, <c>resolve</c> ; api-inventory §2.2 et §3). Lecture seule.
/// Les claims renvoyés sont BRUTS : la garde est appliquée par l'appelant.
/// </summary>
public interface IOdyseeCatalogApi
{
    /// <summary>
    /// Recherche des claims.
    /// </summary>
    /// <param name="query">Requête.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Les claims, non filtrés par la garde.</returns>
    Task<IReadOnlyList<OdyseeClaim>> SearchClaimsAsync(ClaimQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Résout une URL <c>lbry://</c>.
    /// </summary>
    /// <param name="lbryUrl">URL.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>Le claim, ou null s'il est introuvable.</returns>
    Task<OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken);
}
