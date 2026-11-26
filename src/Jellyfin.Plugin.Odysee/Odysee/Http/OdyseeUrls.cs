using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using Microsoft.AspNetCore.WebUtilities;

namespace Jellyfin.Plugin.Odysee.Odysee.Http;

/// <summary>
/// Building and validation of Odysee URLs.
/// </summary>
public static class OdyseeUrls
{
    /// <summary>Proxy SDK (docs/odysee/api-inventory.md §2.2, FE/.env.defaults LBRY_WEB_API).</summary>
    public const string ProxyBase = "https://api.na-backend.odysee.com/api/v1/proxy";

    /// <summary>Lighthouse search (api-inventory §2.1).</summary>
    public const string LighthouseSearch = "https://lighthouse.odysee.tv/search";

    /// <summary>Base of the public RSS attachment (api-inventory §4.3, row 8 of the table).</summary>
    public const string RssMediaBase = "https://odysee.com/$/rss/media/";

    /// <summary>Largest accepted value for <c>rss_exp</c>: 9999-12-31T23:59:59Z (bound of <see cref="DateTimeOffset"/>).</summary>
    private const long MaxUnixSeconds = 253402300799;

    /// <summary>
    /// Hosts accepted for the signed redirect. <c>player.odycdn.com</c>: final host observed (api-inventory §4.3).
    /// <c>secure.odycdn.com</c>: CDN77 signed URL cited in §4.1 (protected content, normally never reached
    /// since the guard excludes it; kept so nothing breaks if Odysee changes its signing host).
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedRedirectHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "player.odycdn.com",
        "secure.odycdn.com",
    };

    /// <summary>
    /// Builds the RSS attachment URL: <c>https://odysee.com/$/rss/media/{name}/{claimId}/{sd6}.mp4</c>.
    /// Only accepts a <see cref="VerifiedFreeClaim"/>, which only <see cref="ClaimAccessGuard"/> produces (ADR-001 §2):
    /// Odysee's server itself calls <c>get</c> behind this URL (api-inventory §1 no. 8).
    /// </summary>
    /// <param name="claim">Claim verified as free.</param>
    /// <returns>The URL.</returns>
    public static Uri BuildRssMediaUrl(VerifiedFreeClaim claim)
    {
        ArgumentNullException.ThrowIfNull(claim);
        return new Uri(
            RssMediaBase + Uri.EscapeDataString(claim.Name) + "/" + claim.ClaimId + "/" + claim.SdHashPrefix + ".mp4",
            UriKind.Absolute);
    }

    /// <summary>
    /// Validates the target of a signed redirect (ADR-003 §3c, RS-M9): absolute, https, port 443 (implicit or
    /// explicit), allow-listed DNS host, no credentials, no literal IP, no control character.
    /// The DNS check "all addresses public" belongs to the IP policy (batch L6).
    /// </summary>
    /// <param name="location">Location header.</param>
    /// <param name="validated">Validated URL.</param>
    /// <returns>True if accepted.</returns>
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
    /// Reads the <c>rss_exp</c> expiry (Unix seconds) of the signed URL if present.
    /// </summary>
    /// <param name="signedUrl">Signed URL.</param>
    /// <returns>The expiry instant, or null if absent, unreadable or outside [0, 253402300799].</returns>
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
    /// Loggable version of a URL (delegates to <see cref="LogRedactor.RedactUrl"/>, ADR-001 §6).
    /// </summary>
    /// <param name="url">URL.</param>
    /// <returns>Masked form.</returns>
    public static string Mask(Uri? url) => LogRedactor.RedactUrl(url);

    /// <summary>
    /// Public odysee.com URL of a claim: <c>https://odysee.com/{name}:{claimId}</c> (form of the RSS links, api-inventory §3).
    /// </summary>
    /// <param name="name">Name.</param>
    /// <param name="claimId">Identifier.</param>
    /// <returns>The URL.</returns>
    public static string BuildWebUrl(string name, string claimId) => ItemIdentity.BuildWebUrl(name, claimId);

    // player.odycdn.com: /v6/streams/{claim_id}/{sd6}.mp4 (api-inventory §4.3). secure.odycdn.com: CDN77 signed URL
    // /<hash>/v6/streams/<id>/<sd>.mp4 (api-inventory §4.1): one hash segment, then /v6/streams/.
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
