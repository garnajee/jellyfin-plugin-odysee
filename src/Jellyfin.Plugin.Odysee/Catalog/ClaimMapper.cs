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
/// Conversion d'un claim Odysee en <see cref="ChannelItemInfo"/> (ADR-002 §1, §5, §6, §6 bis ; ADR-005 §1).
/// </summary>
/// <remarks>
/// Aucune URL fournie par un éditeur n'est copiée dans un champ : <c>ImageUrl</c> reste vide (E1 : la miniature passe
/// par <c>OdyseeImageProvider</c>), <c>People</c> reste vide (<c>PersonInfo.ImageUrl</c> serait téléchargée par
/// l'hôte), titres, tags et noms sont nettoyés, la description est convertie en texte brut. Les seuls liens produits
/// sont construits par le plugin (<c>odysee.com</c>, relais local).
/// </remarks>
public static class ClaimMapper
{
    /// <summary>Clé ProviderIds du claim.</summary>
    public const string ProviderKey = ItemIdentity.ProviderKey;

    /// <summary>Longueur maximale de la description produite, en caractères (RS-F7, réglable plus tard).</summary>
    public const int MaxOverviewLength = 4000;

    /// <summary>Longueur maximale d'un titre produit.</summary>
    public const int MaxTitleLength = 200;

    /// <summary>Longueur maximale d'un tag produit.</summary>
    public const int MaxTagLength = 64;

    /// <summary>Nombre maximal de tags produits.</summary>
    public const int MaxTags = 20;

    /// <summary>
    /// Convertit un claim DÉJÀ évalué par <see cref="ClaimAccessGuard"/>.
    /// </summary>
    /// <param name="claim">Claim évalué.</param>
    /// <param name="externalId">Id externe à clé secrète (<see cref="IItemIdentityProvider"/>), jamais le claim_id.</param>
    /// <param name="mediaPath">URL stable du point de redirection (sans URL signée, sans jeton expirant) ; ignorée pour un élément indisponible.</param>
    /// <param name="codecs">Codecs déclarés.</param>
    /// <param name="sourceRevision">Révision des sources : ajoutée en secondes à DateModified pour que ChannelManager
    /// (forceUpdate si DateModified augmente, v12.4 L1075) réécrive les sources quand la config change.</param>
    /// <param name="officialRating">Classification appliquée (ADR-002 §5, arbitrage A4) ; vide = valeur par défaut.</param>
    /// <param name="unavailableReason">Raison de la garde pour un claim payant, membres ou en location : l'élément est alors
    /// affiché comme indisponible (titre préfixé, message, tag, aucune source ; arbitrage A5). Null : claim lisible.</param>
    /// <param name="includeStudios">Remplir <c>Studios</c> avec le titre de la chaîne (L0.12 non exécuté : faux par défaut).</param>
    /// <returns>L'élément de canal.</returns>
    public static ChannelItemInfo ToChannelItem(
        OdyseeClaim claim,
        string externalId,
        string? mediaPath,
        DeclaredCodecs codecs,
        int sourceRevision = 0,
        string? officialRating = null,
        ClaimAccessReason? unavailableReason = null,
        bool includeStudios = false)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentException.ThrowIfNullOrWhiteSpace(externalId);
        var value = claim.Value ?? throw new ArgumentException("Claim sans valeur.", nameof(claim));
        var claimId = claim.ClaimId ?? throw new ArgumentException("Claim sans identifiant.", nameof(claim));
        var name = claim.Name ?? claimId;

        var unavailable = unavailableReason is { } reason;
        if (unavailable && ContentPolicy.GetAvailability(unavailableReason!.Value) != ClaimAvailability.Unavailable)
        {
            throw new ArgumentException("Seuls les claims payants, membres ou en location sont affichables comme indisponibles.", nameof(unavailableReason));
        }

        if (!unavailable)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        }

        var webUrl = ItemIdentity.BuildWebUrl(name, claimId);
        var released = FromUnix(value.ReleaseTime) ?? FromUnix(claim.Timestamp);
        var modified = (FromUnix(claim.Timestamp) ?? released ?? DateTime.UnixEpoch).AddSeconds(Math.Max(0, sourceRevision));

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

        var notice = unavailable ? ContentPolicy.GetUnavailableNotice(unavailableReason!.Value) : null;
        var prefix = unavailable ? ContentPolicy.GetUnavailableTitlePrefix(unavailableReason!.Value) : null;
        var tags = BuildTags(value.Tags, unavailable);
        var channelTitle = TextSanitizer.SanitizeLine(claim.SigningChannel?.Value?.Title ?? claim.SigningChannel?.Name, MaxTitleLength);

        return new ChannelItemInfo
        {
            // Id stable mais non calculable sans la clé d'identité (constat M3) ; le claim_id, public, est dans ProviderIds.
            Id = externalId,
            Name = prefix is null ? title : prefix + " " + title,
            Type = ChannelItemType.Media,
            MediaType = ChannelMediaType.Video,
            ContentType = ChannelMediaContentType.Clip,
            Overview = BuildOverview(notice, webUrl, value.Description),

            // ImageUrl volontairement jamais renseignée (ADR-005 §1, E1) ; People jamais remplie (ADR-002 §6 bis, RS-F1).
            RunTimeTicks = runTimeTicks,
            PremiereDate = released,
            ProductionYear = released?.Year,
            DateCreated = released,
            DateModified = modified,
            HomePageUrl = webUrl,
            OfficialRating = string.IsNullOrWhiteSpace(officialRating) ? ContentPolicy.DefaultOfficialRating : officialRating.Trim(),
            Tags = tags,
            Studios = includeStudios && channelTitle.Length > 0 ? new List<string> { channelTitle } : new List<string>(),
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [ProviderKey] = claimId },
            MediaSources = unavailable
                ? new List<MediaSourceInfo>()
                : new List<MediaSourceInfo> { BuildMediaSource(claim, mediaPath!, runTimeTicks, codecs, title) },
        };
    }

    /// <summary>
    /// Source statique : Path = point de redirection du plugin (jamais l'URL signée), lecture directe seule.
    /// </summary>
    /// <param name="claim">Claim.</param>
    /// <param name="mediaPath">URL stable.</param>
    /// <param name="runTimeTicks">Durée.</param>
    /// <param name="codecs">Codecs déclarés.</param>
    /// <param name="displayName">Nom de la source (déjà nettoyé) ; jamais le titre brut de l'éditeur.</param>
    /// <returns>La source.</returns>
    public static MediaSourceInfo BuildMediaSource(OdyseeClaim claim, string mediaPath, long? runTimeTicks, DeclaredCodecs codecs, string? displayName = null)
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
            Name = displayName,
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

    private static string BuildOverview(string? notice, string webUrl, string? description)
    {
        // Lien odysee.com construit par le plugin (§6), jamais recopié d'un champ de l'éditeur ; la limite de 4 000
        // caractères s'applique au texte final : seule la description est tronquée.
        var head = notice is null ? webUrl : notice + "\n\n" + webUrl;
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
