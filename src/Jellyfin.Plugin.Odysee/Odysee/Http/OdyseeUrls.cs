// PROTOTYPE phase 0
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.Odysee.Domain;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.Odysee.Odysee.Http;

/// <summary>
/// Construction et validation des URL Odysee.
/// </summary>
public static class OdyseeUrls
{
    /// <summary>Proxy SDK (docs/odysee/api-inventory.md §2.2, FE/.env.defaults LBRY_WEB_API).</summary>
    public const string ProxyBase = "https://api.na-backend.odysee.com/api/v1/proxy";

    /// <summary>Recherche lighthouse (api-inventory §2.1).</summary>
    public const string LighthouseSearch = "https://lighthouse.odysee.tv/search";

    /// <summary>Base de la pièce jointe RSS publique (api-inventory §4.3, ligne 8 du tableau).</summary>
    public const string RssMediaBase = "https://odysee.com/$/rss/media/";

    /// <summary>
    /// Hôtes acceptés pour la redirection signée. <c>player.odycdn.com</c> : hôte final observé (api-inventory §4.3).
    /// <c>secure.odycdn.com</c> : URL signée CDN77 citée en §4.1 (contenus protégés, normalement jamais atteinte
    /// puisque la garde les exclut ; gardée pour ne pas casser si Odysee change d'hôte de signature).
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedRedirectHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "player.odycdn.com",
        "secure.odycdn.com",
    };

    /// <summary>
    /// Construit l'URL de la pièce jointe RSS : <c>https://odysee.com/$/rss/media/{name}/{claimId}/{sd6}.mp4</c>.
    /// À n'appeler QUE pour un claim validé par <see cref="ClaimAccessGuard"/>.
    /// </summary>
    /// <param name="name">Nom du claim.</param>
    /// <param name="claimId">Identifiant (40 hex).</param>
    /// <param name="sdHash">sd_hash complet ou préfixe (≥ 6 hex).</param>
    /// <returns>L'URL.</returns>
    public static Uri BuildRssMediaUrl(string name, string claimId, string sdHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!ClaimAccessGuard.IsClaimId(claimId))
        {
            throw new ArgumentException("Identifiant de claim invalide.", nameof(claimId));
        }

        if (!ClaimAccessGuard.IsSdHash(sdHash))
        {
            throw new ArgumentException("sd_hash invalide.", nameof(sdHash));
        }

        var sd6 = sdHash[..6].ToLowerInvariant();
        return new Uri(RssMediaBase + Uri.EscapeDataString(name) + "/" + claimId + "/" + sd6 + ".mp4", UriKind.Absolute);
    }

    /// <summary>
    /// Valide la cible d'une redirection signée : absolue, https, port par défaut, hôte en liste blanche.
    /// </summary>
    /// <param name="location">En-tête Location.</param>
    /// <param name="validated">URL validée.</param>
    /// <returns>Vrai si acceptée.</returns>
    public static bool TryValidateSignedRedirect(Uri? location, out Uri? validated)
    {
        validated = null;
        if (location is null || !location.IsAbsoluteUri)
        {
            return false;
        }

        if (!string.Equals(location.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || !location.IsDefaultPort
            || !string.IsNullOrEmpty(location.UserInfo)
            || !AllowedRedirectHosts.Contains(location.Host))
        {
            return false;
        }

        validated = location;
        return true;
    }

    /// <summary>
    /// Lit l'expiration <c>rss_exp</c> (secondes Unix) de l'URL signée si présente.
    /// </summary>
    /// <param name="signedUrl">URL signée.</param>
    /// <returns>L'instant d'expiration ou null.</returns>
    public static DateTimeOffset? ReadRssExpiry(Uri signedUrl)
    {
        ArgumentNullException.ThrowIfNull(signedUrl);
        var query = QueryHelpers.ParseQuery(signedUrl.Query);
        if (query.TryGetValue("rss_exp", out var values)
            && long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var exp))
        {
            return DateTimeOffset.FromUnixTimeSeconds(exp);
        }

        return null;
    }

    /// <summary>
    /// Version journalisable d'une URL : la requête (signature, jetons) est masquée.
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>Chaîne sans requête.</returns>
    public static string Mask(Uri? url)
    {
        if (url is null)
        {
            return "(null)";
        }

        if (!url.IsAbsoluteUri)
        {
            return "(relative)";
        }

        var withoutQuery = url.GetLeftPart(UriPartial.Path);
        return string.IsNullOrEmpty(url.Query) ? withoutQuery : withoutQuery + "?***";
    }

    /// <summary>
    /// URL publique odysee.com d'un claim : <c>https://odysee.com/{name}:{claimId}</c> (forme des liens RSS, api-inventory §3).
    /// </summary>
    /// <param name="name">Nom.</param>
    /// <param name="claimId">Identifiant.</param>
    /// <returns>L'URL.</returns>
    public static string BuildWebUrl(string name, string claimId)
        => "https://odysee.com/" + Uri.EscapeDataString(name) + ":" + claimId;
}
