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

    /// <summary>
    /// Vérifie, en temps constant, l'Id externe d'une vidéo d'un canal privé pour la portée de son emplacement.
    /// </summary>
    /// <param name="externalId">Id externe de l'élément.</param>
    /// <param name="claimId">Valeur de <c>ProviderIds["Odysee"]</c>.</param>
    /// <param name="scope">Portée courante de l'emplacement du canal de l'élément.</param>
    /// <returns>Vrai si authentique pour cette portée.</returns>
    bool IsAuthentic(string? externalId, string? claimId, string scope);

    /// <summary>
    /// Vérifie qu'un Id externe est celui du dossier d'une chaîne (créateur) dans une portée d'emplacement
    /// (v0.2.0 étape B) : its folder in « Channels » or its sub-folder in « Subscriptions » (v0.3.0).
    /// </summary>
    /// <param name="externalId">Id externe de l'élément.</param>
    /// <param name="channelClaimId">claim_id de la chaîne lu dans <c>ProviderIds</c>.</param>
    /// <param name="scope">Portée de l'emplacement.</param>
    /// <returns>Vrai si authentique.</returns>
    bool IsAuthenticChannelFolder(string? externalId, string? channelClaimId, string scope);

    /// <summary>
    /// Vérifie qu'un Id externe est celui d'un dossier fixe d'un canal privé (clé logique connue) dans une portée.
    /// </summary>
    /// <param name="externalId">Id externe de l'élément.</param>
    /// <param name="scope">Portée de l'emplacement.</param>
    /// <param name="folderKey">Clé logique du dossier.</param>
    /// <returns>Vrai si authentique.</returns>
    bool IsAuthenticSlotFolder(string? externalId, string scope, string folderKey);
}
