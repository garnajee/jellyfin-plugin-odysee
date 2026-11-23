using System;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>
/// Claim dont la gratuité et l'accès public ont été vérifiés par <see cref="ClaimAccessGuard"/>.
/// C'est le seul type accepté par la voie de flux (ADR-001 §2) : sans lui, aucune URL RSS ni aucun appel de flux.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Constructeur interne, appelé uniquement par <see cref="ClaimAccessGuard"/> (vérifié par un test d'IL).</item>
/// <item>Classe scellée et non <c>record</c> : aucune copie modifiée possible par <c>with</c>.</item>
/// <item>Valeurs copiées au moment de la vérification : modifier ensuite le claim source ne change rien.</item>
/// </list>
/// </remarks>
public sealed class VerifiedFreeClaim
{
    internal VerifiedFreeClaim(string claimId, string name, string sdHash, DateTimeOffset verifiedAt)
    {
        ClaimId = claimId;
        Name = name;
        SdHash = sdHash;
        VerifiedAt = verifiedAt;
    }

    /// <summary>Gets l'identifiant du claim (40 caractères hexadécimaux minuscules).</summary>
    public string ClaimId { get; }

    /// <summary>Gets le nom du claim (validé : ni <c>.</c>, ni <c>..</c>, ni séparateur de chemin).</summary>
    public string Name { get; }

    /// <summary>Gets le <c>sd_hash</c> complet (96 caractères hexadécimaux).</summary>
    public string SdHash { get; }

    /// <summary>Gets les 6 premiers caractères du <c>sd_hash</c>, en minuscules (nom de fichier du flux).</summary>
    public string SdHashPrefix => SdHash[..6].ToLowerInvariant();

    /// <summary>Gets l'instant de la vérification (horloge injectée).</summary>
    public DateTimeOffset VerifiedAt { get; }

    /// <inheritdoc />
    public override string ToString() => "VerifiedFreeClaim(" + ClaimId + ")";
}
