namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>
/// Vérifie qu'un élément de la base est bien un élément Odysee authentique : son <c>ExternalId</c> vaut le HMAC de son
/// <c>claim_id</c> sous la clé d'identité (ADR-002 §1 b, RS-M3). Interface de la couche Security, pour que les couches
/// qui ne peuvent pas dépendre de <c>Catalog</c> ou de <c>Domain</c> (fournisseur d'images) l'utilisent.
/// </summary>
public interface IItemIdentityVerifier
{
    /// <summary>
    /// Vérifie, en temps constant, la correspondance entre l'Id externe et le claim.
    /// </summary>
    /// <param name="externalId">Id externe de l'élément.</param>
    /// <param name="claimId">Valeur de <c>ProviderIds["Odysee"]</c>.</param>
    /// <returns>Vrai si la clé est disponible, le claim bien formé et l'Id externe authentique.</returns>
    bool IsAuthentic(string? externalId, string? claimId);
}
