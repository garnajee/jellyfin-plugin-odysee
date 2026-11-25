// Strict financial guard (ADR-001 §2, ADR-003 §9, audit F1 and F3).
// Rule (docs/odysee/api-inventory.md §1 no. 5 and 8, §3, §7): NEVER build an RSS URL nor call "get" on a paid,
// members-only, rental, unlisted or scheduled claim. Fiat payment (c:purchase:*) leaves "fee" absent: the tags count
// as much as "fee". When in doubt, the guard REFUSES.
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>Reason for the guard decision.</summary>
public enum ClaimAccessReason
{
    /// <summary>Claim missing or malformed (unreadable identifier, name, tag or date). Default value: refusal.</summary>
    Invalid = 0,

    /// <summary>Readable: free, public, MP4 video.</summary>
    Allowed,

    /// <summary>Not a usable MP4 video stream (channel, repost, collection, audio, other container, invalid sd_hash).</summary>
    NotPlayableMedia,

    /// <summary>Mature tag (ADR-002 §5): excluded everywhere.</summary>
    Mature,

    /// <summary>Unlisted or private: excluded (requires a signature).</summary>
    Unlisted,

    /// <summary>Publication scheduled in the future: excluded.</summary>
    Scheduled,

    /// <summary>LBC price non-zero, negative or unreadable.</summary>
    Paid,

    /// <summary>Members only.</summary>
    MembersOnly,

    /// <summary>Fiat purchase.</summary>
    Purchase,

    /// <summary>Fiat rental.</summary>
    Rental,
}

/// <summary>
/// Guard decision. Only a "readable" decision carries a <see cref="VerifiedFreeClaim"/>.
/// </summary>
public sealed class ClaimAccessDecision
{
    internal ClaimAccessDecision(ClaimAccessReason reason, VerifiedFreeClaim? verified)
    {
        Reason = reason;
        Verified = verified;
    }

    /// <summary>Gets the reason.</summary>
    public ClaimAccessReason Reason { get; }

    /// <summary>Gets the verified claim (non-null if and only if the claim is readable).</summary>
    public VerifiedFreeClaim? Verified { get; }

    /// <summary>Gets a value indicating whether the claim is readable.</summary>
    public bool IsAllowed => Verified is not null;

    /// <summary>Gets the availability: readable, displayable as unavailable, or excluded.</summary>
    public ClaimAvailability Availability => IsAllowed ? ClaimAvailability.Playable : ContentPolicy.GetAvailability(Reason);

    /// <summary>Gets a value indicating whether the refusal is financial or access-related (403 response rather than "not readable").</summary>
    public bool IsAccessRestriction => Reason is ClaimAccessReason.Paid or ClaimAccessReason.MembersOnly
        or ClaimAccessReason.Purchase or ClaimAccessReason.Rental or ClaimAccessReason.Unlisted
        or ClaimAccessReason.Scheduled or ClaimAccessReason.Mature;
}

/// <summary>
/// Access guard: a claim is readable only if it is free, public, non-mature and MP4 video.
/// It is the only factory of <see cref="VerifiedFreeClaim"/>.
/// </summary>
public static partial class ClaimAccessGuard
{
    /// <summary>Accepted MIME type (only progressive MP4 is readable without transcoding in 12.x).</summary>
    public const string AcceptedMediaType = "video/mp4";

    /// <summary>Maximum accepted length of a claim name (defensive bound, not coming from Odysee).</summary>
    public const int MaxClaimNameLength = 255;

    /// <summary>
    /// Evaluates a claim. Order: malformed, then excluded (mature, unlisted, scheduled), then unavailable (price,
    /// members, purchase, rental), then media type. A paid AND mature claim is therefore excluded, never displayed.
    /// </summary>
    /// <param name="claim">Claim to evaluate.</param>
    /// <param name="nowUtc">Current instant (injected clock).</param>
    /// <returns>The decision.</returns>
    public static ClaimAccessDecision Evaluate(OdyseeClaim? claim, DateTimeOffset nowUtc)
    {
        var reason = Classify(claim, nowUtc);
        if (reason != ClaimAccessReason.Allowed)
        {
            return new ClaimAccessDecision(reason, null);
        }

        // Classify has verified the presence and shape of each of these values.
        var verified = new VerifiedFreeClaim(claim!.ClaimId!, claim.Name!, claim.Value!.Source!.SdHash!, nowUtc);
        return new ClaimAccessDecision(ClaimAccessReason.Allowed, verified);
    }

    /// <summary>Checks a claim identifier (40 lowercase hexadecimal characters).</summary>
    /// <param name="claimId">Value.</param>
    /// <returns>True if valid.</returns>
    public static bool IsClaimId(string? claimId) => claimId is not null && ClaimIdRegex().IsMatch(claimId);

    /// <summary>Checks an sd_hash (exactly 96 hexadecimal characters).</summary>
    /// <param name="sdHash">Value.</param>
    /// <returns>True if valid.</returns>
    public static bool IsSdHash(string? sdHash) => sdHash is not null && SdHashRegex().IsMatch(sdHash);

    /// <summary>
    /// Checks a claim name meant to become a path segment (audit F3): refuses <c>.</c>, <c>..</c>, the empty
    /// string, <c>/</c>, <c>\</c>, <c>%</c>, <c>?</c>, <c>#</c> and control, format or default-ignorable
    /// characters (invisible).
    /// </summary>
    /// <param name="name">Name.</param>
    /// <returns>True if valid.</returns>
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
    /// Guard for a CHANNEL (claim <c>value_type = "channel"</c>, v0.2.0 step B): valid identifier, valid <c>@...</c>
    /// name, readable tags, neither mature, nor unlisted, nor private. A channel is never read: only its content
    /// (videos) is, and each video goes back through <see cref="Evaluate"/>. When in doubt, refusal.
    /// </summary>
    /// <param name="claim">Raw claim.</param>
    /// <returns>True if the channel can be presented as a folder.</returns>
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
    /// True only for an amount exactly zero, written without sign or exponent (<c>0</c>, <c>0.0</c>, <c>"0"</c>).
    /// Negative, unreadable, absent or object without amount: false (audit F1).
    /// </summary>
    /// <param name="fee">Price.</param>
    /// <returns>True if free.</returns>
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

        // 1. Exclusions (never presented).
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
            // Scheduling tag without a readable date: we cannot prove the date is past.
            return ClaimAccessReason.Scheduled;
        }

        // 2. Financial and access restrictions (displayable as unavailable, never readable).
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

        // 3. Readable media: MP4 video stream with a full sd_hash.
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
