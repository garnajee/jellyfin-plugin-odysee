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
/// Conversion d'un claim Odysee en <see cref="ChannelItemInfo"/> (ADR-002 §1, §5, §6, §6 bis ; ADR-005 §1).
/// </summary>
/// <remarks>
/// Aucune URL fournie par un éditeur n'est copiée dans un champ : <c>ImageUrl</c> reste vide (E1 : la miniature passe
/// par <c>OdyseeImageProvider</c>), <c>People</c> reste vide (<c>PersonInfo.ImageUrl</c> serait téléchargée par
/// l'hôte), titres, tags et noms sont nettoyés, la description est convertie en texte brut. Les seuls liens produits
/// sont construits par le plugin (<c>odysee.com</c>). Aucune source n'est enregistrée : la source est dynamique
/// (<c>IRequiresMediaInfoCallback</c>, ADR-003 §2), si bien que l'hôte ne garde en base ni <c>Path</c> ni
/// <c>channelmediasourceinfos.json</c>.
/// </remarks>
public static class ClaimMapper
{
    /// <summary>Clé ProviderIds du claim.</summary>
    public const string ProviderKey = ItemIdentity.ProviderKey;

    /// <summary>
    /// Décalage ajouté à <c>DateModified</c> au passage au modèle dynamique : <c>ChannelManager</c> force alors la mise à
    /// jour des éléments listés (<c>info.DateModified &gt; item.DateModified</c>, <c>ChannelManager.cs</c> L1075, v12.4),
    /// ce qui remet <c>Path</c> à null et supprime <c>channelmediasourceinfos.json</c> (L1171-1183).
    /// </summary>
    public static readonly TimeSpan SourceModelOffset = TimeSpan.FromSeconds(1);

    /// <summary>Longueur maximale de la description produite, en caractères (RS-F7, réglable plus tard).</summary>
    public const int MaxOverviewLength = 4000;

    /// <summary>Début de la ligne qui nomme la chaîne dans la description d'une vidéo.</summary>
    public const string ChannelLinePrefix = "Chaîne : ";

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
    /// <param name="officialRating">Classification appliquée (ADR-002 §5, arbitrage A4) ; vide = valeur par défaut.</param>
    /// <param name="unavailableReason">Raison de la garde pour un claim payant, membres ou en location : l'élément est alors
    /// affiché comme indisponible (titre préfixé, message, tag, aucune source ; arbitrage A5). Null : claim lisible.</param>
    /// <param name="includeStudios">Remplir <c>Studios</c> avec le titre de la chaîne (L0.12 non exécuté : faux par défaut).</param>
    /// <returns>L'élément de canal.</returns>
    public static ChannelItemInfo ToChannelItem(
        OdyseeClaim claim,
        string externalId,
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
            Overview = BuildOverview(notice, webUrl, channelTitle, value.Description),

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
            // Toujours vide : modèle dynamique (ADR-003 §2) ; ChannelManager efface alors Path et le JSON enregistré.
            MediaSources = new List<MediaSourceInfo>(),
        };
    }

    private static DateTime? FromUnix(long? seconds)
        => seconds is > 0 and < 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(seconds.Value).UtcDateTime : null;

    private static string BuildOverview(string? notice, string webUrl, string channelTitle, string? description)
    {
        // Lien odysee.com construit par le plugin (§6), jamais recopié d'un champ de l'éditeur ; nom de la chaîne nettoyé
        // (aucune URL, v0.2.0 étape B). La limite de 4 000 caractères s'applique au texte final : seule la description
        // est tronquée.
        var head = notice is null ? webUrl : notice + "\n\n" + webUrl;
        if (channelTitle.Length > 0)
        {
            head = head + "\n" + ChannelLinePrefix + channelTitle;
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
