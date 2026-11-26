using System;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>
/// Claim whose freeness and public access were verified by <see cref="ClaimAccessGuard"/>.
/// It is the only type accepted by the stream path (ADR-001 §2): without it, no RSS URL and no stream call.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Internal constructor, called only by <see cref="ClaimAccessGuard"/> (checked by an IL test).</item>
/// <item>Sealed class and not a <c>record</c>: no modified copy is possible through <c>with</c>.</item>
/// <item>Values copied at verification time: modifying the source claim afterwards changes nothing.</item>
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

    /// <summary>Gets the claim identifier (40 lowercase hexadecimal characters).</summary>
    public string ClaimId { get; }

    /// <summary>Gets the claim name (validated: neither <c>.</c>, nor <c>..</c>, nor a path separator).</summary>
    public string Name { get; }

    /// <summary>Gets the full <c>sd_hash</c> (96 hexadecimal characters).</summary>
    public string SdHash { get; }

    /// <summary>Gets the first 6 characters of the <c>sd_hash</c>, lowercase (stream file name).</summary>
    public string SdHashPrefix => SdHash[..6].ToLowerInvariant();

    /// <summary>Gets the instant of the verification (injected clock).</summary>
    public DateTimeOffset VerifiedAt { get; }

    /// <inheritdoc />
    public override string ToString() => "VerifiedFreeClaim(" + ClaimId + ")";
}
