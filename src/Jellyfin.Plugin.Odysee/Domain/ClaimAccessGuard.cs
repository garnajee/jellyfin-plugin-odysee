// PROTOTYPE phase 0
// Garde financière stricte. Règle (docs/odysee/api-inventory.md §3, §4.1, §4.3, §7) :
// ne JAMAIS construire d'URL RSS / appeler get sur un claim payant, réservé aux membres, en location,
// non répertorié ou programmé. Le paiement fiat (c:purchase:*) laisse « fee » absent : les tags comptent autant que fee.
using System;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>Résultat de la garde.</summary>
public enum ClaimAccessReason
{
    /// <summary>Lisible.</summary>
    Allowed,

    /// <summary>Claim absent ou mal formé.</summary>
    Invalid,

    /// <summary>Pas un stream vidéo MP4.</summary>
    NotPlayableMedia,

    /// <summary>Prix strictement positif ou illisible.</summary>
    Paid,

    /// <summary>Réservé aux membres.</summary>
    MembersOnly,

    /// <summary>Achat ou location fiat.</summary>
    PurchaseOrRental,

    /// <summary>Non répertorié (exige une signature).</summary>
    Unlisted,

    /// <summary>Publication programmée dans le futur.</summary>
    Scheduled,
}

/// <summary>Décision de la garde.</summary>
/// <param name="Reason">Raison.</param>
public readonly record struct ClaimAccessDecision(ClaimAccessReason Reason)
{
    /// <summary>Gets a value indicating whether le claim est lisible.</summary>
    public bool IsAllowed => Reason == ClaimAccessReason.Allowed;

    /// <summary>Gets a value indicating whether le refus est d'ordre financier ou d'accès (→ 403).</summary>
    public bool IsAccessRestriction => Reason is ClaimAccessReason.Paid or ClaimAccessReason.MembersOnly
        or ClaimAccessReason.PurchaseOrRental or ClaimAccessReason.Unlisted or ClaimAccessReason.Scheduled;
}

/// <summary>
/// Garde d'accès : un claim est lisible seulement s'il est gratuit, sans restriction et en vidéo MP4.
/// </summary>
public static partial class ClaimAccessGuard
{
    /// <summary>Type MIME accepté (seul le MP4 progressif est lisible sans transcodage en 12.x).</summary>
    public const string AcceptedMediaType = "video/mp4";

    /// <summary>
    /// Évalue un claim. En cas de doute (champ illisible), la garde REFUSE.
    /// </summary>
    /// <param name="claim">Claim à évaluer.</param>
    /// <param name="nowUtc">Instant courant (injectable pour les tests).</param>
    /// <returns>La décision.</returns>
    public static ClaimAccessDecision Evaluate(OdyseeClaim? claim, DateTimeOffset nowUtc)
    {
        if (claim?.Value is null || !IsClaimId(claim.ClaimId) || string.IsNullOrWhiteSpace(claim.Name))
        {
            return new(ClaimAccessReason.Invalid);
        }

        var value = claim.Value;

        // 1. Restrictions financières et d'accès (vérifiées en premier : ce sont les plus graves).
        if (value.Fee is not null && !IsZeroFee(value.Fee))
        {
            return new(ClaimAccessReason.Paid);
        }

        if (value.Tags is not null)
        {
            foreach (var raw in value.Tags)
            {
                var tag = raw?.Trim() ?? string.Empty;
                if (tag.StartsWith("c:members-only", StringComparison.OrdinalIgnoreCase)
                    || tag.StartsWith("c:members", StringComparison.OrdinalIgnoreCase))
                {
                    return new(ClaimAccessReason.MembersOnly);
                }

                if (IsTagOrPrefixed(tag, "c:purchase") || IsTagOrPrefixed(tag, "c:rental"))
                {
                    return new(ClaimAccessReason.PurchaseOrRental);
                }

                if (IsTagOrPrefixed(tag, "c:unlisted"))
                {
                    return new(ClaimAccessReason.Unlisted);
                }
            }
        }

        if (value.ReleaseTime is long release && release > nowUtc.ToUnixTimeSeconds())
        {
            return new(ClaimAccessReason.Scheduled);
        }

        // 2. Média lisible : stream vidéo MP4 avec un sd_hash exploitable.
        if (!string.Equals(claim.ValueType, "stream", StringComparison.OrdinalIgnoreCase)
            || (value.StreamType is not null && !string.Equals(value.StreamType, "video", StringComparison.OrdinalIgnoreCase))
            || !string.Equals(value.Source?.MediaType, AcceptedMediaType, StringComparison.OrdinalIgnoreCase)
            || !IsSdHash(value.Source?.SdHash))
        {
            return new(ClaimAccessReason.NotPlayableMedia);
        }

        return new(ClaimAccessReason.Allowed);
    }

    /// <summary>Vérifie un identifiant de claim (40 caractères hexadécimaux).</summary>
    /// <param name="claimId">Valeur.</param>
    /// <returns>Vrai si valide.</returns>
    public static bool IsClaimId(string? claimId) => claimId is not null && ClaimIdRegex().IsMatch(claimId);

    /// <summary>Vérifie un sd_hash (au moins 6 caractères hexadécimaux).</summary>
    /// <param name="sdHash">Valeur.</param>
    /// <returns>Vrai si valide.</returns>
    public static bool IsSdHash(string? sdHash) => sdHash is not null && SdHashRegex().IsMatch(sdHash);

    internal static bool IsZeroFee(ClaimFee fee)
    {
        decimal amount;
        switch (fee.Amount.ValueKind)
        {
            case JsonValueKind.Number:
                if (!fee.Amount.TryGetDecimal(out amount))
                {
                    return false;
                }

                break;
            case JsonValueKind.String:
                if (!decimal.TryParse(fee.Amount.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out amount))
                {
                    return false;
                }

                break;
            default:
                // Objet fee présent sans montant lisible : on refuse.
                return false;
        }

        return amount <= 0m;
    }

    private static bool IsTagOrPrefixed(string tag, string control)
        => string.Equals(tag, control, StringComparison.OrdinalIgnoreCase)
           || tag.StartsWith(control + ":", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex("^[0-9a-f]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex ClaimIdRegex();

    [GeneratedRegex("^[0-9a-f]{6,}$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex SdHashRegex();
}
