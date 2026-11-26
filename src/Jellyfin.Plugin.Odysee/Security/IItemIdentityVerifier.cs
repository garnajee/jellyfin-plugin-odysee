namespace Jellyfin.Plugin.Odysee.Security;

/// <summary>
/// Checks that a database item is indeed an authentic Odysee item: its <c>ExternalId</c> equals the HMAC of its
/// <c>claim_id</c> under the identity key (ADR-002 §1 b, RS-M3). Interface of the Security layer, so that the layers
/// that cannot depend on <c>Catalog</c> or <c>Domain</c> (image provider) can use it.
/// </summary>
public interface IItemIdentityVerifier
{
    /// <summary>
    /// Checks, in constant time, the match between the external Id and the claim.
    /// </summary>
    /// <param name="externalId">External Id of the item.</param>
    /// <param name="claimId">Value of <c>ProviderIds["Odysee"]</c>.</param>
    /// <returns>True if the key is available, the claim well formed and the external Id authentic.</returns>
    bool IsAuthentic(string? externalId, string? claimId);

    /// <summary>
    /// Checks, in constant time, the external Id of a video of a private channel for the scope of its slot.
    /// </summary>
    /// <param name="externalId">External Id of the item.</param>
    /// <param name="claimId">Value of <c>ProviderIds["Odysee"]</c>.</param>
    /// <param name="scope">Current scope of the slot of the item's channel.</param>
    /// <returns>True if authentic for this scope.</returns>
    bool IsAuthentic(string? externalId, string? claimId, string scope);

    /// <summary>
    /// Checks that an external Id is that of the folder of a channel (creator) in a slot scope
    /// (v0.2.0 step B): its folder in "Channels" or its sub-folder in "Subscriptions" (v0.3.0).
    /// </summary>
    /// <param name="externalId">External Id of the item.</param>
    /// <param name="channelClaimId">claim_id of the channel read from <c>ProviderIds</c>.</param>
    /// <param name="scope">Scope of the slot.</param>
    /// <returns>True if authentic.</returns>
    bool IsAuthenticChannelFolder(string? externalId, string? channelClaimId, string scope);

    /// <summary>
    /// Checks that an external Id is that of a fixed folder of a private channel (known logical key) in a scope.
    /// </summary>
    /// <param name="externalId">External Id of the item.</param>
    /// <param name="scope">Scope of the slot.</param>
    /// <param name="folderKey">Logical key of the folder.</param>
    /// <returns>True if authentic.</returns>
    bool IsAuthenticSlotFolder(string? externalId, string scope, string folderKey);
}
