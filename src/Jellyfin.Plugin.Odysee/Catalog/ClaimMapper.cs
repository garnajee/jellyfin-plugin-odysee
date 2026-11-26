using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Conversion of an Odysee claim into a <see cref="ChannelItemInfo"/> (ADR-002 §1, §5, §6, §6 bis; ADR-005 §1).
/// </summary>
/// <remarks>
/// No publisher-supplied URL is copied into a field: <c>ImageUrl</c> stays empty (E1: the thumbnail goes through
/// <c>OdyseeImageProvider</c>), <c>People</c> stays empty (<c>PersonInfo.ImageUrl</c> would be downloaded by the
/// host), titles, tags and names are cleaned, the description is converted to plain text. The only links produced
/// are built by the plugin (<c>odysee.com</c>). No source is stored: the source is dynamic
/// (<c>IRequiresMediaInfoCallback</c>, ADR-003 §2), so the host keeps neither <c>Path</c> nor
/// <c>channelmediasourceinfos.json</c> in its database.
/// </remarks>
public static class ClaimMapper
{
    /// <summary>ProviderIds key of the claim.</summary>
    public const string ProviderKey = ItemIdentity.ProviderKey;

    /// <summary>
    /// Offset added to <c>DateModified</c> when switching to the dynamic model: <c>ChannelManager</c> then forces the
    /// update of listed items (<c>info.DateModified &gt; item.DateModified</c>, <c>ChannelManager.cs</c> L1075, v12.4),
    /// which resets <c>Path</c> to null and removes <c>channelmediasourceinfos.json</c> (L1171-1183).
    /// </summary>
    public static readonly TimeSpan SourceModelOffset = TimeSpan.FromSeconds(1);

    /// <summary>Maximum length of the produced description, in characters (RS-F7, adjustable later).</summary>
    public const int MaxOverviewLength = 4000;

    /// <summary>Maximum length of a produced title.</summary>
    public const int MaxTitleLength = 200;

    /// <summary>Maximum length of a produced tag.</summary>
    public const int MaxTagLength = 64;

    /// <summary>Maximum number of produced tags.</summary>
    public const int MaxTags = 20;

    /// <summary>
    /// Converts a claim ALREADY evaluated by <see cref="ClaimAccessGuard"/>.
    /// </summary>
    /// <param name="claim">Evaluated claim.</param>
    /// <param name="externalId">External Id with a secret key (<see cref="IItemIdentityProvider"/>), never the claim_id.</param>
    /// <param name="unavailableReason">Guard reason for a paid, members-only or rental claim: the item is then
    /// shown as unavailable (prefixed title, message, tag, no source; trade-off A5). Null: playable claim.</param>
    /// <param name="includeStudios">Fill <c>Studios</c> with the channel title (L0.12 not run: false by default).</param>
    /// <param name="language">Language of the labels, notice and channel line (null: English).</param>
    /// <returns>The channel item.</returns>
    public static ChannelItemInfo ToChannelItem(
        OdyseeClaim claim,
        string externalId,
        ClaimAccessReason? unavailableReason = null,
        bool includeStudios = false,
        string? language = null)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentException.ThrowIfNullOrWhiteSpace(externalId);
        var value = claim.Value ?? throw new ArgumentException("Claim has no value.", nameof(claim));
        var claimId = claim.ClaimId ?? throw new ArgumentException("Claim has no identifier.", nameof(claim));
        var name = claim.Name ?? claimId;

        var unavailable = unavailableReason is { } reason;
        if (unavailable && ContentPolicy.GetAvailability(unavailableReason!.Value) != ClaimAvailability.Unavailable)
        {
            throw new ArgumentException("Only paid, members-only or rental claims can be shown as unavailable.", nameof(unavailableReason));
        }

        var webUrl = ItemIdentity.BuildWebUrl(name, claimId);
        var released = FromUnix(value.ReleaseTime) ?? FromUnix(claim.Timestamp);
        var modified = (FromUnix(claim.Timestamp) ?? released ?? DateTime.UnixEpoch).Add(SourceModelOffset);

        long? runTimeTicks = value.Video?.Duration is long seconds && seconds > 0 ? TimeSpan.FromSeconds(seconds).Ticks : null;
        var title = TextSanitizer.SanitizeLine(value.Title, MaxTitleLength);
        if (title.Length == 0)
        {
            title = TextSanitizer.SanitizeLine(name, MaxTitleLength);
        }

        if (title.Length == 0)
        {
            title = "Odysee";
        }

        var notice = unavailable ? ContentPolicy.GetUnavailableNotice(unavailableReason!.Value, language) : null;
        var prefix = unavailable ? ContentPolicy.GetUnavailableTitlePrefix(unavailableReason!.Value, language) : null;
        var tags = BuildTags(value.Tags, unavailable);
        var channelTitle = TextSanitizer.SanitizeLine(claim.SigningChannel?.Value?.Title ?? claim.SigningChannel?.Name, MaxTitleLength);

        return new ChannelItemInfo
        {
            // Stable Id but not computable without the identity key (finding M3); the public claim_id is in ProviderIds.
            Id = externalId,
            Name = prefix is null ? title : prefix + " " + title,
            Type = ChannelItemType.Media,
            MediaType = ChannelMediaType.Video,
            ContentType = ChannelMediaContentType.Clip,
            Overview = BuildOverview(notice, webUrl, PluginText.Get(language, TextKey.ChannelLinePrefix), channelTitle, value.Description),

            // ImageUrl deliberately never set (ADR-005 §1, E1); People never filled (ADR-002 §6 bis, RS-F1).
            RunTimeTicks = runTimeTicks,
            PremiereDate = released,
            ProductionYear = released?.Year,
            DateCreated = released,
            DateModified = modified,
            HomePageUrl = webUrl,

            // No OfficialRating since v0.3.0 (A4 revoked): items stay unrated; mature content is excluded by the guard.
            Tags = tags,
            Studios = includeStudios && channelTitle.Length > 0 ? new List<string> { channelTitle } : new List<string>(),
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ProviderKey] = claimId },
            // Always empty: dynamic model (ADR-003 §2); ChannelManager then clears Path and the stored JSON.
            MediaSources = new List<MediaSourceInfo>(),
        };
    }

    private static DateTime? FromUnix(long? seconds)
        => seconds is > 0 and < 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value).UtcDateTime : null;

    private static string BuildOverview(string? notice, string webUrl, string channelLinePrefix, string channelTitle, string? description)
    {
        // odysee.com link built by the plugin (§6), never copied from a publisher field; channel name cleaned
        // (no URL, v0.2.0 step B). The 4,000-character limit applies to the final text: only the description
        // is truncated.
        var head = notice is null ? webUrl : notice + "\n\n" + webUrl;
        if (channelTitle.Length > 0)
        {
            head = head + "\n" + channelLinePrefix + channelTitle;
        }

        var room = MaxOverviewLength - head.Length - 2;
        var body = room > 0 ? TextSanitizer.ToPlainText(description, room) : string.Empty;
        return body.Length == 0 ? head : head + "\n\n" + body;
    }

    private static List<string> BuildTags(IEnumerable<string>? raw, bool unavailable)
    {
        var tags = new List<string>();
        foreach (var tag in raw ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(tag) || tag.TrimStart().StartsWith(ContentPolicy.ControlTagPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var cleaned = TextSanitizer.SanitizeLine(tag, MaxTagLength);
            if (cleaned.Length > 0 && !tags.Contains(cleaned, StringComparer.OrdinalIgnoreCase))
            {
                tags.Add(cleaned);
            }

            if (tags.Count >= MaxTags)
            {
                break;
            }
        }

        if (unavailable)
        {
            tags.Add(ContentPolicy.UnavailableTag);
        }

        return tags;
    }
}
