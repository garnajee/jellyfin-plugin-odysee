using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Domain;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions;

/// <summary>URL de flux signée. NE JAMAIS LA JOURNALISER EN CLAIR (<c>Security.LogRedactor</c>).</summary>
/// <param name="Url">URL signée.</param>
/// <param name="ExpiresAt">Expiration annoncée (<c>rss_exp</c>), si connue.</param>
public sealed record SignedStreamUrl(Uri Url, DateTimeOffset? ExpiresAt)
{
    /// <inheritdoc />
    public override string ToString() => "SignedStreamUrl(***)";
}

/// <summary>
/// Localisation du flux d'un claim (voie RSS au lot L3, api-inventory §4.3).
/// </summary>
/// <remarks>
/// N'accepte qu'un <see cref="VerifiedFreeClaim"/>, que seule <see cref="ClaimAccessGuard"/> produit : aucun appel de
/// flux sans garde, par construction (ADR-001 §2). C'est l'unique dépendance d'<c>Odysee.Abstractions</c> vers
/// <c>Domain</c>, écart nommé et vérifié par le test d'architecture.
/// </remarks>
public interface IOdyseeStreamLocator
{
    /// <summary>
    /// Obtient une URL signée fraîche.
    /// </summary>
    /// <param name="claim">Claim vérifié gratuit.</param>
    /// <param name="cancellationToken">Jeton d'annulation.</param>
    /// <returns>L'URL signée, ou null si Odysee ne la fournit pas.</returns>
    Task<SignedStreamUrl?> LocateAsync(VerifiedFreeClaim claim, CancellationToken cancellationToken);
}
