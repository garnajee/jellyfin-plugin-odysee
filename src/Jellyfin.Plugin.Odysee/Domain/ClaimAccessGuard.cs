// Garde financière stricte (ADR-001 §2, ADR-003 §9, audit F1 et F3).
// Règle (docs/odysee/api-inventory.md §1 n° 5 et 8, §3, §7) : ne JAMAIS construire d'URL RSS ni appeler « get » sur un
// claim payant, réservé aux membres, en location, non répertorié ou programmé. Le paiement fiat (c:purchase:*) laisse
// « fee » absent : les tags comptent autant que « fee ». En cas de doute, la garde REFUSE.
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>Raison de la décision de la garde.</summary>
public enum ClaimAccessReason
{
    /// <summary>Claim absent ou mal formé (identifiant, nom, tag ou date illisible). Valeur par défaut : refus.</summary>
    Invalid = 0,

    /// <summary>Lisible : gratuit, public, vidéo MP4.</summary>
    Allowed,

    /// <summary>Pas un flux vidéo MP4 exploitable (chaîne, repost, collection, audio, autre conteneur, sd_hash invalide).</summary>
    NotPlayableMedia,

    /// <summary>Tag mature (ADR-002 §5) : exclu partout.</summary>
    Mature,

    /// <summary>Non répertorié ou privé : exclu (exige une signature).</summary>
    Unlisted,

    /// <summary>Publication programmée dans le futur : exclue.</summary>
    Scheduled,

    /// <summary>Prix LBC non nul, négatif ou illisible.</summary>
    Paid,

    /// <summary>Réservé aux membres.</summary>
    MembersOnly,

    /// <summary>Achat fiat.</summary>
    Purchase,

    /// <summary>Location fiat.</summary>
    Rental,
}

/// <summary>
/// Décision de la garde. Seule une décision « lisible » porte un <see cref="VerifiedFreeClaim"/>.
/// </summary>
public sealed class ClaimAccessDecision
{
    internal ClaimAccessDecision(ClaimAccessReason reason, VerifiedFreeClaim? verified)
    {
        Reason = reason;
        Verified = verified;
    }

    /// <summary>Gets la raison.</summary>
    public ClaimAccessReason Reason { get; }

    /// <summary>Gets le claim vérifié (non null si et seulement si le claim est lisible).</summary>
    public VerifiedFreeClaim? Verified { get; }

    /// <summary>Gets a value indicating whether le claim est lisible.</summary>
    public bool IsAllowed => Verified is not null;

    /// <summary>Gets la disponibilité : lisible, affichable comme indisponible, ou exclu.</summary>
    public ClaimAvailability Availability => IsAllowed ? ClaimAvailability.Playable : ContentPolicy.GetAvailability(Reason);

    /// <summary>Gets a value indicating whether le refus est d'ordre financier ou d'accès (réponse 403 plutôt que « non lisible »).</summary>
    public bool IsAccessRestriction => Reason is ClaimAccessReason.Paid or ClaimAccessReason.MembersOnly
        or ClaimAccessReason.Purchase or ClaimAccessReason.Rental or ClaimAccessReason.Unlisted
        or ClaimAccessReason.Scheduled or ClaimAccessReason.Mature;
}

/// <summary>
/// Garde d'accès : un claim est lisible seulement s'il est gratuit, public, non mature et en vidéo MP4.
/// C'est la seule fabrique de <see cref="VerifiedFreeClaim"/>.
/// </summary>
public static partial class ClaimAccessGuard
{
    /// <summary>Type MIME accepté (seul le MP4 progressif est lisible sans transcodage en 12.x).</summary>
    public const string AcceptedMediaType = "video/mp4";

    /// <summary>Longueur maximale acceptée d'un nom de claim (borne défensive, non issue d'Odysee).</summary>
    public const int MaxClaimNameLength = 255;

    /// <summary>
    /// Évalue un claim. Ordre : mal formé, puis exclu (mature, non répertorié, programmé), puis indisponible (prix,
    /// membres, achat, location), puis type de média. Un claim payant ET mature est donc exclu, jamais affiché.
    /// </summary>
    /// <param name="claim">Claim à évaluer.</param>
    /// <param name="nowUtc">Instant courant (horloge injectée).</param>
    /// <returns>La décision.</returns>
    public static ClaimAccessDecision Evaluate(OdyseeClaim? claim, DateTimeOffset nowUtc)
    {
        var reason = Classify(claim, nowUtc);
        if (reason != ClaimAccessReason.Allowed)
        {
            return new ClaimAccessDecision(reason, null);
        }

        // Classify a vérifié la présence et la forme de chacune de ces valeurs.
        var verified = new VerifiedFreeClaim(claim!.ClaimId!, claim.Name!, claim.Value!.Source!.SdHash!, nowUtc);
        return new ClaimAccessDecision(ClaimAccessReason.Allowed, verified);
    }

    /// <summary>Vérifie un identifiant de claim (40 caractères hexadécimaux minuscules).</summary>
    /// <param name="claimId">Valeur.</param>
    /// <returns>Vrai si valide.</returns>
    public static bool IsClaimId(string? claimId) => claimId is not null && ClaimIdRegex().IsMatch(claimId);

    /// <summary>Vérifie un sd_hash (exactement 96 caractères hexadécimaux).</summary>
    /// <param name="sdHash">Valeur.</param>
    /// <returns>Vrai si valide.</returns>
    public static bool IsSdHash(string? sdHash) => sdHash is not null && SdHashRegex().IsMatch(sdHash);

    /// <summary>
    /// Vérifie un nom de claim destiné à devenir un segment de chemin (audit F3) : refus de <c>.</c>, <c>..</c>, du
    /// vide, de <c>/</c>, <c>\</c>, <c>%</c>, <c>?</c>, <c>#</c> et des caractères de contrôle, de format ou
    /// ignorables par défaut (invisibles).
    /// </summary>
    /// <param name="name">Nom.</param>
    /// <returns>Vrai si valide.</returns>
    public static bool IsValidClaimName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxClaimNameLength || name is "." or "..")
        {
            return false;
        }

        foreach (var rune in name.EnumerateRunes())
        {
            if (rune.Value is '/' or '\\' or '%' or '?' or '#'
                || rune == System.Text.Rune.ReplacementChar
                || TagNormalizer.IsDefaultIgnorable(rune)
                || System.Text.Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control
                    or System.Globalization.UnicodeCategory.Format
                    or System.Globalization.UnicodeCategory.Surrogate)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Garde d'une CHAÎNE (claim <c>value_type = "channel"</c>, v0.2.0 étape B) : identifiant valide, nom <c>@…</c>
    /// valide, tags lisibles, ni mature, ni non répertoriée, ni privée. Une chaîne n'est jamais lue : seul son contenu
    /// (vidéos) l'est, et chaque vidéo repasse par <see cref="Evaluate"/>. En cas de doute, refus.
    /// </summary>
    /// <param name="claim">Claim brut.</param>
    /// <returns>Vrai si la chaîne peut être présentée comme dossier.</returns>
    public static bool IsListableChannel(OdyseeClaim? claim)
    {
        if (claim is null || claim.Value is null || !IsClaimId(claim.ClaimId) || !IsValidClaimName(claim.Name)
            || !string.Equals(claim.ValueType, "channel", StringComparison.Ordinal)
            || !claim.Name!.StartsWith('@'))
        {
            return false;
        }

        if (!TryNormalizeTags(claim.Value.Tags, out var tags))
        {
            return false;
        }

        return !tags.Exists(t => ContentPolicy.IsMatureTag(t)
            || t.StartsWith(ContentPolicy.UnlistedTagPrefix, StringComparison.Ordinal)
            || t.StartsWith(ContentPolicy.PrivateTagPrefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// Vrai seulement pour un montant exactement nul, écrit sans signe ni exposant (<c>0</c>, <c>0.0</c>, <c>"0"</c>).
    /// Négatif, illisible, absent ou objet sans montant : faux (audit F1).
    /// </summary>
    /// <param name="fee">Prix.</param>
    /// <returns>Vrai si gratuit.</returns>
    internal static bool IsZeroFee(ClaimFee fee)
    {
        var text = fee.Amount.ValueKind switch
        {
            JsonValueKind.Number => fee.Amount.GetRawText(),
            JsonValueKind.String => fee.Amount.GetString(),
            _ => null,
        };

        return text is not null && ZeroAmountRegex().IsMatch(text);
    }

    private static ClaimAccessReason Classify(OdyseeClaim? claim, DateTimeOffset nowUtc)
    {
        var value = claim?.Value;
        if (claim is null || value is null || !IsClaimId(claim.ClaimId) || !IsValidClaimName(claim.Name))
        {
            return ClaimAccessReason.Invalid;
        }

        if (!TryNormalizeTags(value.Tags, out var tags))
        {
            return ClaimAccessReason.Invalid;
        }

        // 1. Exclusions (jamais présentées).
        if (tags.Exists(ContentPolicy.IsMatureTag))
        {
            return ClaimAccessReason.Mature;
        }

        if (tags.Exists(t => t.StartsWith(ContentPolicy.UnlistedTagPrefix, StringComparison.Ordinal)
                             || t.StartsWith(ContentPolicy.PrivateTagPrefix, StringComparison.Ordinal)))
        {
            return ClaimAccessReason.Unlisted;
        }

        var releaseState = value.ReleaseTimeState;
        if (releaseState == TimestampState.Unreadable)
        {
            return ClaimAccessReason.Invalid;
        }

        var released = releaseState == TimestampState.Valid
            && value.ReleaseTime is long release
            && release <= nowUtc.ToUnixTimeSeconds();
        if (releaseState == TimestampState.Valid && !released)
        {
            return ClaimAccessReason.Scheduled;
        }

        if (!released && tags.Exists(t => t.StartsWith(ContentPolicy.ScheduledTagPrefix, StringComparison.Ordinal)))
        {
            // Tag de programmation sans date lisible : on ne peut pas prouver que la date est passée.
            return ClaimAccessReason.Scheduled;
        }

        // 2. Restrictions financières et d'accès (affichables comme indisponibles, jamais lisibles).
        if (value.Fee is not null && !IsZeroFee(value.Fee))
        {
            return ClaimAccessReason.Paid;
        }

        if (tags.Exists(t => t.StartsWith(ContentPolicy.MembersTagPrefix, StringComparison.Ordinal)))
        {
            return ClaimAccessReason.MembersOnly;
        }

        if (tags.Exists(t => t.StartsWith(ContentPolicy.PurchaseTagPrefix, StringComparison.Ordinal)
                             || t.StartsWith(ContentPolicy.LegacyPurchaseTagPrefix, StringComparison.Ordinal)))
        {
            return ClaimAccessReason.Purchase;
        }

        if (tags.Exists(t => t.StartsWith(ContentPolicy.RentalTagPrefix, StringComparison.Ordinal)
                             || t.StartsWith(ContentPolicy.LegacyRentalTagPrefix, StringComparison.Ordinal)))
        {
            return ClaimAccessReason.Rental;
        }

        // 3. Média lisible : flux vidéo MP4 avec un sd_hash complet.
        if (!string.Equals(claim.ValueType, "stream", StringComparison.Ordinal)
            || (value.StreamType is not null && !string.Equals(value.StreamType, "video", StringComparison.Ordinal))
            || !string.Equals(value.Source?.MediaType, AcceptedMediaType, StringComparison.OrdinalIgnoreCase)
            || !IsSdHash(value.Source?.SdHash))
        {
            return ClaimAccessReason.NotPlayableMedia;
        }

        return ClaimAccessReason.Allowed;
    }

    private static bool TryNormalizeTags(List<string>? rawTags, out List<string> tags)
    {
        tags = new List<string>(rawTags?.Count ?? 0);
        if (rawTags is null)
        {
            return true;
        }

        foreach (var raw in rawTags)
        {
            if (!TagNormalizer.TryNormalize(raw, out var normalized))
            {
                return false;
            }

            if (normalized.Length > 0)
            {
                tags.Add(normalized);
            }
        }

        return true;
    }

    [GeneratedRegex(@"^[0-9a-f]{40}\z", RegexOptions.CultureInvariant)]
    private static partial Regex ClaimIdRegex();

    [GeneratedRegex(@"^[0-9a-fA-F]{96}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SdHashRegex();

    [GeneratedRegex(@"^0+(\.0+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex ZeroAmountRegex();
}
