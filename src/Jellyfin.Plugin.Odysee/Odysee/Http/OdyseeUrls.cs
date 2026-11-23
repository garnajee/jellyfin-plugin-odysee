using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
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

    /// <summary>Plus grande valeur acceptée pour <c>rss_exp</c> : 9999-12-31T23:59:59Z (borne de <see cref="DateTimeOffset"/>).</summary>
    private const long MaxUnixSeconds = 253402300799;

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
    /// N'accepte qu'un <see cref="VerifiedFreeClaim"/>, que seule <see cref="ClaimAccessGuard"/> produit (ADR-001 §2) :
    /// le serveur d'Odysee appelle lui-même <c>get</c> derrière cette URL (api-inventory §1 n° 8).
    /// </summary>
    /// <param name="claim">Claim vérifié gratuit.</param>
    /// <returns>L'URL.</returns>
    public static Uri BuildRssMediaUrl(VerifiedFreeClaim claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        return new Uri(
            RssMediaBase + Uri.EscapeDataString(claim.Name) + "/" + claim.ClaimId + "/" + claim.SdHashPrefix + ".mp4",
            UriKind.Absolute);
    }

    /// <summary>
    /// Valide la cible d'une redirection signée (ADR-003 §3c, RS-M9) : absolue, https, port 443 (implicite ou
    /// explicite), hôte DNS en liste blanche, ni identifiants, ni IP littérale, ni caractère de contrôle.
    /// La vérification DNS « toutes les adresses publiques » relève de la politique d'IP (lot L6).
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
            || location.Port != 443
            || !string.IsNullOrEmpty(location.UserInfo)
            || location.HostNameType != UriHostNameType.Dns
            || !string.IsNullOrEmpty(location.Fragment)
            || location.OriginalString.Any(char.IsControl)
            || !AllowedRedirectHosts.Contains(location.Host)
            || !HasExpectedPath(location))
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
    /// <returns>L'instant d'expiration, ou null si absente, illisible ou hors de [0, 253402300799].</returns>
    public static DateTimeOffset? ReadRssExpiry(Uri signedUrl)
    {
        ArgumentNullException.ThrowIfNull(signedUrl);
        var query = QueryHelpers.ParseQuery(signedUrl.Query);
        if (query.TryGetValue("rss_exp", out var values)
            && long.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var exp)
            && exp is >= 0 and <= MaxUnixSeconds)
        {
            return DateTimeOffset.FromUnixTimeSeconds(exp);
        }

        return null;
    }

    /// <summary>
    /// Version journalisable d'une URL (délègue à <see cref="LogRedactor.RedactUrl"/>, ADR-001 §6).
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>Forme masquée.</returns>
    public static string Mask(Uri? url) => LogRedactor.RedactUrl(url);

    /// <summary>
    /// URL publique odysee.com d'un claim : <c>https://odysee.com/{name}:{claimId}</c> (forme des liens RSS, api-inventory §3).
    /// </summary>
    /// <param name="name">Nom.</param>
    /// <param name="claimId">Identifiant.</param>
    /// <returns>L'URL.</returns>
    public static string BuildWebUrl(string name, string claimId) => ItemIdentity.BuildWebUrl(name, claimId);

    // player.odycdn.com : /v6/streams/{claim_id}/{sd6}.mp4 (api-inventory §4.3). secure.odycdn.com : URL signée CDN77
    // /<hash>/v6/streams/<id>/<sd>.mp4 (api-inventory §4.1) : un segment de hachage, puis /v6/streams/.
    private static bool HasExpectedPath(Uri location)
    {
        var path = location.AbsolutePath;
        if (string.Equals(location.Host, "player.odycdn.com", StringComparison.OrdinalIgnoreCase))
        {
            return path.StartsWith("/v6/streams/", StringComparison.Ordinal);
        }

        var secondSlash = path.IndexOf('/', 1);
        return path.StartsWith('/') && secondSlash > 1 && path.AsSpan(secondSlash).StartsWith("/v6/streams/", StringComparison.Ordinal);
    }
}
