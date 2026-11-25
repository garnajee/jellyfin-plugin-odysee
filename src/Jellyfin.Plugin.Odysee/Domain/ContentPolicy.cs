using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace Jellyfin.Plugin.Odysee.Domain;

/// <summary>
/// Content policy: mature tags, Odysee control tags, classification and "unavailable" labels
/// (ADR-002 §5 and §6, arbitrations A4 and A5 of <c>docs/decisions.md</c>).
/// </summary>
public static class ContentPolicy
{
    /// <summary>Tag added to items displayed as unavailable (ADR-002 §6).</summary>
    public const string UnavailableTag = "odysee:indisponible";

    /// <summary>Prefix of the control tags (<c>INTERNAL_TAG_PREFIX</c>, tags.ts).</summary>
    public const string ControlTagPrefix = "c:";

    /// <summary>Members-only content (<c>MEMBERS_ONLY_CONTENT_TAG</c>), compared as a prefix.</summary>
    public const string MembersTagPrefix = "c:members";

    /// <summary>Fiat purchase (<c>PURCHASE_TAG</c>), compared as a prefix (ADR-003 §9: <c>c:purchase*</c>).</summary>
    public const string PurchaseTagPrefix = "c:purchase";

    /// <summary>Old form of the fiat purchase (<c>PURCHASE_TAG_OLD</c>).</summary>
    public const string LegacyPurchaseTagPrefix = "purchase:";

    /// <summary>Fiat rental (<c>RENTAL_TAG</c>), compared as a prefix.</summary>
    public const string RentalTagPrefix = "c:rental";

    /// <summary>Old form of the rental (<c>RENTAL_TAG_OLD</c>).</summary>
    public const string LegacyRentalTagPrefix = "rental:";

    /// <summary>Unlisted (<c>VISIBILITY_TAGS.UNLISTED</c>), compared as a prefix.</summary>
    public const string UnlistedTagPrefix = "c:unlisted";

    /// <summary>Private (<c>VISIBILITY_TAGS.PRIVATE</c>, still a draft on the Odysee side), compared as a prefix.</summary>
    public const string PrivateTagPrefix = "c:private";

    /// <summary>Scheduled publication (<c>SCHEDULED_TAGS</c>: <c>c:scheduled:hide</c>, <c>c:scheduled:show</c>,
    /// <c>c:scheduled-livestream</c>), compared as a prefix.</summary>
    public const string ScheduledTagPrefix = "c:scheduled";

    /// <summary>
    /// Mature tags, copied from <c>MATURE_TAGS</c> in <c>OdyseeTeam/odysee-frontend</c>,
    /// <c>ui/constants/tags.ts</c>, commit <c>b092a747eee79dacd23001716da0aaebdf96b0a6</c> (read on 2026-11-20).
    /// Exact comparison on the tag normalized by <see cref="TagNormalizer"/>.
    /// </summary>
    /// <remarks>
    /// Exhaustiveness NOT VERIFIED: only the claim's tags are seen; an entire channel marked mature, or a badly
    /// marked video, passes this filter (ADR-002 §5).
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
    /// Gets the tags excluded on the <c>claim_search not_tags</c> query side for the discovery lists (exact match on the
    /// Odysee side; the guard catches the variants and prefixes).
    /// </summary>
    public static IReadOnlyList<string> CatalogExcludedTags { get; } = BuildCatalogExcludedTags();

    /// <summary>
    /// Indicates whether a normalized tag is mature.
    /// </summary>
    /// <param name="normalizedTag">Normalized tag.</param>
    /// <returns>True if mature.</returns>
    public static bool IsMatureTag(string normalizedTag) => MatureTags.Contains(normalizedTag);

    /// <summary>
    /// Availability matching a guard reason.
    /// </summary>
    /// <param name="reason">Reason.</param>
    /// <returns>The availability.</returns>
    public static ClaimAvailability GetAvailability(ClaimAccessReason reason) => reason switch
    {
        ClaimAccessReason.Allowed => ClaimAvailability.Playable,
        ClaimAccessReason.Paid or ClaimAccessReason.Purchase or ClaimAccessReason.Rental or ClaimAccessReason.MembersOnly
            => ClaimAvailability.Unavailable,
        _ => ClaimAvailability.Excluded,
    };

    /// <summary>
    /// Title prefix of an unavailable item (ADR-002 §6), in the configured language.
    /// </summary>
    /// <param name="reason">Guard reason.</param>
    /// <param name="language">Language (null: English).</param>
    /// <returns>The prefix, or null when the reason is not shown as unavailable.</returns>
    public static string? GetUnavailableTitlePrefix(ClaimAccessReason reason, string? language = null)
        => PrefixKey(reason) is { } key ? PluginText.Get(language, key) : null;

    /// <summary>
    /// First description line of an unavailable item (ADR-002 §6), in the configured language.
    /// </summary>
    /// <param name="reason">Guard reason.</param>
    /// <param name="language">Language (null: English).</param>
    /// <returns>The text, or null when the reason is not shown as unavailable.</returns>
    public static string? GetUnavailableNotice(ClaimAccessReason reason, string? language = null)
        => NoticeKey(reason) is { } key ? PluginText.Get(language, key) : null;

    /// <summary>
    /// Text key of the title prefix of an unavailable item.
    /// </summary>
    /// <param name="reason">Guard reason.</param>
    /// <returns>The key, or null.</returns>
    public static TextKey? PrefixKey(ClaimAccessReason reason) => reason switch
    {
        ClaimAccessReason.Paid or ClaimAccessReason.Purchase => TextKey.PaidPrefix,
        ClaimAccessReason.MembersOnly => TextKey.MembersPrefix,
        ClaimAccessReason.Rental => TextKey.RentalPrefix,
        _ => null,
    };

    /// <summary>
    /// Text key of the notice of an unavailable item.
    /// </summary>
    /// <param name="reason">Guard reason.</param>
    /// <returns>The key, or null.</returns>
    public static TextKey? NoticeKey(ClaimAccessReason reason) => reason switch
    {
        ClaimAccessReason.Paid or ClaimAccessReason.Purchase => TextKey.PaidNotice,
        ClaimAccessReason.MembersOnly => TextKey.MembersNotice,
        ClaimAccessReason.Rental => TextKey.RentalNotice,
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

/// <summary>Availability of a claim for Jellyfin.</summary>
public enum ClaimAvailability
{
    /// <summary>Excluded: never presented (mature, unlisted, scheduled, malformed, not readable).</summary>
    Excluded = 0,

    /// <summary>Presentable as unavailable (paid, members, rental), without any playback source (A5).</summary>
    Unavailable,

    /// <summary>Readable: free, public, MP4 video.</summary>
    Playable,
}
