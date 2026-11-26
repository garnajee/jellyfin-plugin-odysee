using System;

namespace Jellyfin.Plugin.Odysee.Odysee.Abstractions;

/// <summary>
/// Builds the resized thumbnail URL (api-inventory §1 no. 24:
/// <c>thumbnails.odycdn.com/optimize/s:W:H/...</c>, observed, NOT VERIFIED live). Implemented in batch L6, behind
/// the anti-SSRF fetcher (ADR-005).
/// </summary>
public interface IOdyseeThumbnailUrlBuilder
{
    /// <summary>
    /// Builds the URL.
    /// </summary>
    /// <param name="sourceUrl">Claim thumbnail URL.</param>
    /// <param name="width">Desired width.</param>
    /// <param name="height">Desired height.</param>
    /// <returns>The URL, or null if the source is not acceptable.</returns>
    Uri? Build(Uri sourceUrl, int width, int height);
}
