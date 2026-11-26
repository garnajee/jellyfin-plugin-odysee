using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Images;

/// <summary>
/// Square channel thumbnail for the channel playlists (v0.4.2): the same path as <see cref="OdyseeImageProvider"/>
/// (Odysee resizer only, anti-SSRF <see cref="SafeImageFetcher"/>, 15 min disk cache bounded at 500 MB, ADR-005 §1),
/// but WITHOUT the <c>claim_search</c> fallback: the thumbnail URL must already be known from the channel search that
/// found the channel (<see cref="ThumbnailUrlCache"/>), so a channel playlist never costs an extra Odysee API call. No
/// direct fallback to the publisher host (RS-F2); the publisher URL is never returned nor stored.
/// </summary>
public sealed class ChannelThumbnailSource : IChannelThumbnailSource
{
    /// <summary>Side requested from the resizer: Jellyfin shows a playlist as a square card (aspect ratio 1, Playlist.cs v12.4).</summary>
    public const int Side = 300;

    private readonly ThumbnailUrlCache _thumbnails;
    private readonly IOdyseeThumbnailUrlBuilder _urlBuilder;
    private readonly SafeImageFetcher _fetcher;
    private readonly DiskCache _cache;
    private readonly ILogger<ChannelThumbnailSource> _logger;
    private readonly IOdyseeSettings? _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelThumbnailSource"/> class.
    /// </summary>
    /// <param name="thumbnails">Thumbnail URLs learnt while listing (only source of the URL).</param>
    /// <param name="urlBuilder">Resizer URL builder.</param>
    /// <param name="fetcher">Anti-SSRF image fetcher.</param>
    /// <param name="cache">Disk cache.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="settings">Settings (master switch, thumbnail duration).</param>
    public ChannelThumbnailSource(
        ThumbnailUrlCache thumbnails,
        IOdyseeThumbnailUrlBuilder urlBuilder,
        SafeImageFetcher fetcher,
        DiskCache cache,
        ILogger<ChannelThumbnailSource> logger,
        IOdyseeSettings? settings = null)
    {
        _thumbnails = thumbnails;
        _urlBuilder = urlBuilder;
        _fetcher = fetcher;
        _cache = cache;
        _logger = logger;
        _settings = settings;
    }

    /// <inheritdoc />
    /// <remarks>
    /// From the disk cache or with one request to the Odysee resizer; a failure is never cached.
    /// </remarks>
    public async Task<DiskCacheEntry?> GetAsync(string claimId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(claimId) || !(_settings?.Enabled ?? true)
            || !_thumbnails.TryGet(claimId, out var url) || !Uri.TryCreate(url, UriKind.Absolute, out var source)
            || _urlBuilder.Build(source, Side, Side) is not { } resized)
        {
            return null;
        }

        try
        {
            return await _cache.GetOrAddAsync(
                CacheNamespace.Images,
                claimId + ":" + Side + "x" + Side,
                async ct =>
                {
                    // Only path: the Odysee resizer. The publisher URL is never called directly (RS-F2).
                    var result = await _fetcher.FetchAsync(resized.AbsoluteUri, ct).ConfigureAwait(false);
                    return result.IsSuccess && result.ContentType is { } contentType ? new DiskCacheEntry(result.Content, contentType) : null;
                },
                _settings?.ThumbnailTtl ?? DiskCache.ThumbnailTtl,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            _logger.LogWarning("Channel thumbnail unavailable ({ErrorType})", ex.GetType().Name);
            return null;
        }
    }
}
