using System;
using System.Globalization;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;

namespace Jellyfin.Plugin.Odysee.Odysee.Http;

/// <summary>
/// Redimensionneur de miniatures d'Odysee : <c>https://thumbnails.odycdn.com/optimize/s:L:H/quality:85/plain/&lt;url&gt;</c>
/// (api-inventory §1 n° 24 ; VÉRIFIÉ L0.5 : 200 <c>image/webp</c>, 6 à 54 Kio). Hôte de redirection éventuel et
/// comportement sur une URL hostile NON VÉRIFIÉS (Q6) : le récupérateur sûr s'applique à la réponse.
/// </summary>
public sealed class OdyseeThumbnailUrlBuilder : IOdyseeThumbnailUrlBuilder
{
    /// <summary>Hôte du redimensionneur.</summary>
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

        // La normalisation de l'URI peut décoder %7C : contrôle sur la forme finale, celle que le récupérateur validera.
        return Uri.TryCreate(text, UriKind.Absolute, out var result)
            && result.AbsoluteUri.Length <= MaxResultLength
            && !result.AbsoluteUri.Contains('|', StringComparison.Ordinal)
            ? result
            : null;
    }
}
