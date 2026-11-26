using System;

namespace Jellyfin.Plugin.Odysee.Caching;

/// <summary>
/// Key convention shared between the catalog (which learns a claim's thumbnail URL while listing it) and the
/// image provider (which reads it back), on top of the bounded memory cache (ADR-005 §1, §4). Only used as a URL
/// to pass to the Odysee resizer: never handed to Jellyfin, never downloaded directly.
/// </summary>
public sealed class ThumbnailUrlCache
{
    /// <summary>How long a thumbnail URL is kept (same as hydrated claims, ADR-005 §4).</summary>
    public static readonly TimeSpan TimeToLive = TimeSpan.FromMinutes(5);

    private const int MaxUrlLength = 2048;
    private readonly BoundedMemoryCache _cache;

    /// <summary>
    /// Initializes a new instance of the <see cref="ThumbnailUrlCache"/> class.
    /// </summary>
    /// <param name="cache">The plugin's bounded memory cache.</param>
    public ThumbnailUrlCache(BoundedMemoryCache cache)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
    }

    /// <summary>
    /// Remembers a claim's thumbnail URL (ignored if empty or oversized).
    /// </summary>
    /// <param name="claimId">Claim identifier.</param>
    /// <param name="url">Thumbnail URL published by the publisher.</param>
    public void Remember(string claimId, string? url)
    {
        if (string.IsNullOrEmpty(claimId) || string.IsNullOrWhiteSpace(url) || url.Length > MaxUrlLength)
        {
            return;
        }

        _cache.Set(KeyOf(claimId), url, 128 + (2L * url.Length), TimeToLive);
    }

    /// <summary>
    /// Reads back a claim's thumbnail URL.
    /// </summary>
    /// <param name="claimId">Claim identifier.</param>
    /// <param name="url">URL if known.</param>
    /// <returns>True if the URL is known and not expired.</returns>
    public bool TryGet(string claimId, out string? url)
    {
        url = null;
        return !string.IsNullOrEmpty(claimId) && _cache.TryGet(KeyOf(claimId), out url) && url is not null;
    }

    private static string KeyOf(string claimId) => "odysee:thumb:" + claimId;
}
