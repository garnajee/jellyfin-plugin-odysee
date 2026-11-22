using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>
/// Politique de contenu : tags matures, tags de contrôle Odysee, classification et libellés « indisponible »
/// (ADR-002 §5 et §6, arbitrages A4 et A5 de <c>docs/decisions.md</c>).
/// </summary>
public static class ContentPolicy
{
    /// <summary>
    /// Classification appliquée par défaut aux éléments Odysee (arbitrage A4, 2026-11-20).
    /// </summary>
    public const string DefaultOfficialRating = "PG-13";

    /// <summary>Tag ajouté aux éléments affichés comme indisponibles (ADR-002 §6).</summary>
    public const string UnavailableTag = "odysee:indisponible";

    /// <summary>Préfixe des tags de contrôle (<c>INTERNAL_TAG_PREFIX</c>, tags.ts).</summary>
    public const string ControlTagPrefix = "c:";

    /// <summary>Contenu réservé aux membres (<c>MEMBERS_ONLY_CONTENT_TAG</c>), comparé en préfixe.</summary>
    public const string MembersTagPrefix = "c:members";

    /// <summary>Achat fiat (<c>PURCHASE_TAG</c>), comparé en préfixe (ADR-003 §9 : <c>c:purchase*</c>).</summary>
    public const string PurchaseTagPrefix = "c:purchase";

    /// <summary>Ancienne forme de l'achat fiat (<c>PURCHASE_TAG_OLD</c>).</summary>
    public const string LegacyPurchaseTagPrefix = "purchase:";

    /// <summary>Location fiat (<c>RENTAL_TAG</c>), comparée en préfixe.</summary>
    public const string RentalTagPrefix = "c:rental";

    /// <summary>Ancienne forme de la location (<c>RENTAL_TAG_OLD</c>).</summary>
    public const string LegacyRentalTagPrefix = "rental:";

    /// <summary>Non répertorié (<c>VISIBILITY_TAGS.UNLISTED</c>), comparé en préfixe.</summary>
    public const string UnlistedTagPrefix = "c:unlisted";

    /// <summary>Privé (<c>VISIBILITY_TAGS.PRIVATE</c>, encore une ébauche côté Odysee), comparé en préfixe.</summary>
    public const string PrivateTagPrefix = "c:private";

    /// <summary>Publication programmée (<c>SCHEDULED_TAGS</c> : <c>c:scheduled:hide</c>, <c>c:scheduled:show</c>,
    /// <c>c:scheduled-livestream</c>), comparée en préfixe.</summary>
    public const string ScheduledTagPrefix = "c:scheduled";

    /// <summary>
    /// Tags matures, recopiés de <c>MATURE_TAGS</c> dans <c>OdyseeTeam/odysee-frontend</c>,
    /// <c>ui/constants/tags.ts</c>, commit <c>b092a747eee79dacd23001716da0aaebdf96b0a6</c> (lu le 2026-11-20).
    /// Comparaison exacte sur le tag normalisé par <see cref="TagNormalizer"/>.
    /// </summary>
    /// <remarks>
    /// Exhaustivité NON VÉRIFIÉE : seuls les tags du claim sont vus ; une chaîne entière marquée mature, ou une vidéo
    /// mal marquée, passe ce filtre (ADR-002 §5).
    /// </remarks>
    public static readonly FrozenSet<string> MatureTags = new[]
    {
        "porn",
        "porno",
        "nsfw",
        "mature",
        "xxx",
        "sex",
        "creampie",
        "blowjob",
        "handjob",
        "boobs",
        "big boobs",
        "big dick",
        "pussy",
        "cumshot",
        "anal",
        "hard fucking",
        "ass",
        "fuck",
        "hentai",
    }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Gets les tags exclus côté requête <c>claim_search not_tags</c> pour les listes de découverte (correspondance exacte côté
    /// Odysee ; la garde rattrape les variantes et les préfixes).
    /// </summary>
    public static IReadOnlyList<string> CatalogExcludedTags { get; } = BuildCatalogExcludedTags();

    /// <summary>
    /// Indique si un tag normalisé est mature.
    /// </summary>
    /// <param name="normalizedTag">Tag normalisé.</param>
    /// <returns>Vrai si mature.</returns>
    public static bool IsMatureTag(string normalizedTag) => MatureTags.Contains(normalizedTag);

    /// <summary>
    /// Disponibilité correspondant à une raison de la garde.
    /// </summary>
    /// <param name="reason">Raison.</param>
    /// <returns>La disponibilité.</returns>
    public static ClaimAvailability GetAvailability(ClaimAccessReason reason) => reason switch
    {
        ClaimAccessReason.Allowed => ClaimAvailability.Playable,
        ClaimAccessReason.Paid or ClaimAccessReason.Purchase or ClaimAccessReason.Rental or ClaimAccessReason.MembersOnly
            => ClaimAvailability.Unavailable,
        _ => ClaimAvailability.Excluded,
    };

    /// <summary>
    /// Préfixe de titre d'un élément indisponible (ADR-002 §6).
    /// </summary>
    /// <param name="reason">Raison de la garde.</param>
    /// <returns>Le préfixe, ou null si la raison ne correspond pas à un élément affiché comme indisponible.</returns>
    public static string? GetUnavailableTitlePrefix(ClaimAccessReason reason) => reason switch
    {
        ClaimAccessReason.Paid or ClaimAccessReason.Purchase => "[Payant]",
        ClaimAccessReason.MembersOnly => "[Membres]",
        ClaimAccessReason.Rental => "[Location]",
        _ => null,
    };

    /// <summary>
    /// Première ligne de la description d'un élément indisponible (ADR-002 §6).
    /// </summary>
    /// <param name="reason">Raison de la garde.</param>
    /// <returns>Le texte, ou null si la raison ne correspond pas à un élément affiché comme indisponible.</returns>
    public static string? GetUnavailableNotice(ClaimAccessReason reason) => reason switch
    {
        ClaimAccessReason.Paid or ClaimAccessReason.Purchase
            => "Contenu payant sur Odysee : lecture impossible dans Jellyfin. Aucun achat n'est jamais effectué par Jellyfin.",
        ClaimAccessReason.MembersOnly
            => "Contenu réservé aux membres sur Odysee : lecture impossible dans Jellyfin. Aucune adhésion n'est jamais souscrite par Jellyfin.",
        ClaimAccessReason.Rental
            => "Contenu en location sur Odysee : lecture impossible dans Jellyfin. Aucune location n'est jamais effectuée par Jellyfin.",
        _ => null,
    };

    private static string[] BuildCatalogExcludedTags()
    {
        var tags = new List<string>
        {
            "c:members-only",
            "c:purchase",
            "c:rental",
            "c:unlisted",
            "c:private",
        };
        foreach (var tag in MatureTags)
        {
            tags.Add(tag);
        }

        tags.Sort(StringComparer.Ordinal);
        return tags.ToArray();
    }
}

/// <summary>Disponibilité d'un claim pour Jellyfin.</summary>
public enum ClaimAvailability
{
    /// <summary>Exclu : jamais présenté (mature, non répertorié, programmé, mal formé, non lisible).</summary>
    Excluded = 0,

    /// <summary>Présentable comme indisponible (payant, membres, location), sans aucune source de lecture (A5).</summary>
    Unavailable,

    /// <summary>Lisible : gratuit, public, vidéo MP4.</summary>
    Playable,
}
