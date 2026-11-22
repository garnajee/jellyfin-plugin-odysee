using System;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions;

/// <summary>
/// Construction de l'URL de miniature redimensionnée (api-inventory §1 n° 24 :
/// <c>thumbnails.odycdn.com/optimize/s:W:H/…</c>, observé, NON VÉRIFIÉ en réel). Implémentation au lot L6, derrière
/// le récupérateur anti-SSRF (ADR-005).
/// </summary>
public interface IOdyseeThumbnailUrlBuilder
{
    /// <summary>
    /// Construit l'URL.
    /// </summary>
    /// <param name="sourceUrl">URL de miniature du claim.</param>
    /// <param name="width">Largeur souhaitée.</param>
    /// <param name="height">Hauteur souhaitée.</param>
    /// <returns>L'URL, ou null si la source n'est pas acceptable.</returns>
    Uri? Build(Uri sourceUrl, int width, int height);
}
