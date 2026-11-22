// PROTOTYPE phase 0
using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>Codecs déclarés dans les MediaStreams (null = inconnu).</summary>
/// <param name="VideoCodec">Codec vidéo.</param>
/// <param name="AudioCodec">Codec audio.</param>
public readonly record struct DeclaredCodecs(string? VideoCodec, string? AudioCodec);

/// <summary>
/// Conversion d'un claim Odysee en <see cref="ChannelItemInfo"/>.
/// </summary>
public static class ClaimMapper
{
    /// <summary>Clé ProviderIds du claim.</summary>
    public const string ProviderKey = ItemIdentity.ProviderKey;

    /// <summary>
    /// Convertit un claim DÉJÀ validé par <see cref="ClaimAccessGuard"/>.
    /// </summary>
    /// <param name="claim">Claim validé.</param>
    /// <param name="externalId">Id externe à clé secrète (<see cref="IItemIdentityProvider"/>), jamais le claim_id.</param>
    /// <param name="mediaPath">URL stable du point de redirection (sans URL signée, sans jeton expirant).</param>
    /// <param name="codecs">Codecs déclarés.</param>
    /// <param name="sourceRevision">Révision des sources : ajoutée en secondes à DateModified pour que ChannelManager
    /// (forceUpdate si DateModified augmente, v12.4 L1075) réécrive les sources quand la config change.</param>
    /// <param name="officialRating">Classification appliquée (ADR-002 §5, arbitrage A4) ; vide = valeur par défaut.</param>
    /// <returns>L'élément de canal.</returns>
    public static ChannelItemInfo ToChannelItem(OdyseeClaim claim, string externalId, string mediaPath, DeclaredCodecs codecs, int sourceRevision = 0, string? officialRating = null)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentException.ThrowIfNullOrWhiteSpace(externalId);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        var value = claim.Value ?? throw new ArgumentException("Claim sans valeur.", nameof(claim));
        var claimId = claim.ClaimId ?? throw new ArgumentException("Claim sans identifiant.", nameof(claim));
        var name = claim.Name ?? claimId;

        var webUrl = ItemIdentity.BuildWebUrl(name, claimId);
        var released = FromUnix(value.ReleaseTime) ?? FromUnix(claim.Timestamp);
        var modified = (FromUnix(claim.Timestamp) ?? released ?? DateTime.UnixEpoch).AddSeconds(Math.Max(0, sourceRevision));

        long? runTimeTicks = value.Video?.Duration is long seconds && seconds > 0 ? TimeSpan.FromSeconds(seconds).Ticks : null;
        var channelTitle = claim.SigningChannel?.Value?.Title ?? claim.SigningChannel?.Name;

        var overview = string.IsNullOrWhiteSpace(value.Description) ? webUrl : value.Description.Trim() + "\n\n" + webUrl;

        var item = new ChannelItemInfo
        {
            // Id stable mais non calculable sans la clé d'identité (constat M3) ; le claim_id, public, est dans ProviderIds.
            Id = externalId,
            Name = string.IsNullOrWhiteSpace(value.Title) ? name : value.Title.Trim(),
            Type = ChannelItemType.Media,
            MediaType = ChannelMediaType.Video,
            ContentType = ChannelMediaContentType.Clip,
            Overview = overview,
            ImageUrl = IsHttpsUrl(value.Thumbnail?.Url) ? value.Thumbnail!.Url : null,
            RunTimeTicks = runTimeTicks,
            PremiereDate = released,
            ProductionYear = released?.Year,
            DateCreated = released,
            DateModified = modified,
            HomePageUrl = webUrl,
            OfficialRating = string.IsNullOrWhiteSpace(officialRating) ? ContentPolicy.DefaultOfficialRating : officialRating.Trim(),
            Tags = (value.Tags ?? new List<string>())
                .Where(t => !string.IsNullOrWhiteSpace(t) && !t.StartsWith("c:", StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(20)
                .ToList(),
            Studios = string.IsNullOrWhiteSpace(channelTitle) ? new List<string>() : new List<string> { channelTitle.Trim() },
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ProviderKey] = claimId },
            MediaSources = new List<MediaSourceInfo> { BuildMediaSource(claim, mediaPath, runTimeTicks, codecs) },
        };

        return item;
    }

    /// <summary>
    /// Source statique : Path = point de redirection du plugin (jamais l'URL signée), lecture directe seule.
    /// </summary>
    /// <param name="claim">Claim.</param>
    /// <param name="mediaPath">URL stable.</param>
    /// <param name="runTimeTicks">Durée.</param>
    /// <param name="codecs">Codecs déclarés.</param>
    /// <returns>La source.</returns>
    public static MediaSourceInfo BuildMediaSource(OdyseeClaim claim, string mediaPath, long? runTimeTicks, DeclaredCodecs codecs)
    {
        ArgumentNullException.ThrowIfNull(claim);
        var video = claim.Value?.Video;
        var streams = new List<MediaStream>
        {
            // Un flux vidéo est TOUJOURS déclaré : sinon MediaSourceManager.GetPlaybackMediaSources (v12.4 L182-197)
            // déclenche une sonde ffprobe distante à chaque lecture.
            new()
            {
                Type = MediaStreamType.Video,
                Index = 0,
                IsDefault = true,
                Codec = codecs.VideoCodec,
                Width = video?.Width is > 0 ? video.Width : null,
                Height = video?.Height is > 0 ? video.Height : null,
            },
        };

        if (codecs.AudioCodec is not null)
        {
            // Un flux audio à codec inconnu ferait échouer la lecture directe : on ne le déclare que si le codec est fixé.
            streams.Add(new MediaStream
            {
                Type = MediaStreamType.Audio,
                Index = 1,
                IsDefault = true,
                Codec = codecs.AudioCodec,
            });
        }

        return new MediaSourceInfo
        {
            // Id laissé vide : ChannelManager.NormalizeMediaSources lui donne l'Id de l'élément.
            Path = mediaPath,
            Protocol = MediaProtocol.Http,
            IsRemote = true,
            Container = "mp4",
            Size = claim.Value?.Source?.Size,
            RunTimeTicks = runTimeTicks,
            Name = claim.Value?.Title,
            Type = MediaSourceType.Default,
            SupportsTranscoding = false,
            SupportsDirectStream = false,
            SupportsDirectPlay = true,
            SupportsProbing = false,
            IsInfiniteStream = false,
            RequiresOpening = false,
            RequiresClosing = false,
            MediaStreams = streams,
        };
    }

    private static DateTime? FromUnix(long? seconds)
        => seconds is > 0 and < 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value).UtcDateTime : null;

    private static bool IsHttpsUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
}
