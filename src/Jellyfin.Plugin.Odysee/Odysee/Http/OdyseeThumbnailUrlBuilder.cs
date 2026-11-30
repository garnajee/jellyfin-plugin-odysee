using System;
using System.Globalization;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;

namespace Jellyfin.Plugin.Odysee.Odysee.Http;

/// <summary>
/// Odysee thumbnail resizer: <c>https://thumbnails.odycdn.com/optimize/s:W:H/quality:85/plain/&lt;url&gt;</c>
/// (api-inventory §1 no. 24; VERIFIED L0.5: 200 <c>image/webp</c>, 6 to 54 KiB). Possible redirect host and
/// behavior on a hostile URL NOT VERIFIED (Q6): the safe fetcher applies to the response.
/// </summary>
public sealed class OdyseeThumbnailUrlBuilder : IOdyseeThumbnailUrlBuilder
{
    /// <summary>Resizer host.</summary>
    public const string ResizerHost = "thumbnails.odycdn.com";

    private const int MaxDimension = 2000;
    private const int MaxResultLength = 2048;

    /// <inheritdoc />
    public Uri? Build(Uri sourceUrl, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(sourceUrl);
        if (width is < 1 or > MaxDimension || height is < 1 or > MaxDimension)
        {
            return null;
        }

        if (!sourceUrl.IsAbsoluteUri || sourceUrl.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(sourceUrl.UserInfo)
            || sourceUrl.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 || !sourceUrl.IsDefaultPort)
        {
            return null;
        }

        var absolute = sourceUrl.AbsoluteUri;
        var text = "https://" + ResizerHost + "/optimize/s:" + width.ToString(CultureInfo.InvariantCulture) + ":"
            + height.ToString(CultureInfo.InvariantCulture) + "/quality:85/plain/" + absolute;
        if (text.Length > MaxResultLength || text.Contains('|', StringComparison.Ordinal))
        {
            return null;
        }

        // URI normalization may decode %7C: check on the final form, the one the fetcher will validate.
        return Uri.TryCreate(text, UriKind.Absolute, out var result)
            && result.AbsoluteUri.Length <= MaxResultLength
            && !result.AbsoluteUri.Contains('|', StringComparison.Ordinal)
                ? result
                : null;
    }
}
