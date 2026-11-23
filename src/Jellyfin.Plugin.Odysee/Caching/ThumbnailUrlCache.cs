using System;

namespace Jellyfin.Plugin.Odysee.Caching;

/// <summary>
/// Convention de clés partagée entre le catalogue (qui apprend l'URL de miniature d'un claim en le listant) et le
/// fournisseur d'images (qui la relit), au-dessus du cache mémoire borné (ADR-005 §1, §4). Sert uniquement d'URL
/// à passer au redimensionneur Odysee : jamais remise à Jellyfin, jamais téléchargée directement.
/// </summary>
public sealed class ThumbnailUrlCache
{
    /// <summary>Durée de conservation d'une URL de miniature (comme les claims hydratés, ADR-005 §4).</summary>
    public static readonly TimeSpan TimeToLive = TimeSpan.FromMinutes(5);

    private const int MaxUrlLength = 2048;
    private readonly BoundedMemoryCache _cache;

    /// <summary>
    /// Initializes a new instance of the <see cref="ThumbnailUrlCache"/> class.
    /// </summary>
    /// <param name="cache">Cache mémoire borné du plugin.</param>
    public ThumbnailUrlCache(BoundedMemoryCache cache)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
    }

    /// <summary>
    /// Mémorise l'URL de miniature d'un claim (ignorée si vide ou démesurée).
    /// </summary>
    /// <param name="claimId">Identifiant du claim.</param>
    /// <param name="url">URL de miniature publiée par l'éditeur.</param>
    public void Remember(string claimId, string? url)
    {
        if (string.IsNullOrEmpty(claimId) || string.IsNullOrWhiteSpace(url) || url.Length > MaxUrlLength)
        {
            return;
        }

        _cache.Set(KeyOf(claimId), url, 128 + (2L * url.Length), TimeToLive);
    }

    /// <summary>
    /// Relit l'URL de miniature d'un claim.
    /// </summary>
    /// <param name="claimId">Identifiant du claim.</param>
    /// <param name="url">URL si connue.</param>
    /// <returns>Vrai si l'URL est connue et non expirée.</returns>
    public bool TryGet(string claimId, out string? url)
    {
        url = null;
        return !string.IsNullOrEmpty(claimId) && _cache.TryGet(KeyOf(claimId), out url) && url is not null;
    }

    private static string KeyOf(string claimId) => "odysee:thumb:" + claimId;
}
