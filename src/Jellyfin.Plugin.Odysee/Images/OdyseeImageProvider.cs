using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Images;

/// <summary>
/// Thumbnails of the channel items (ADR-005 §1): the publisher URL is never handed to Jellyfin
/// (<c>ImageUrl</c> always empty, E1). The image is requested from the Odysee resizer, through the safe fetcher
/// (<see cref="SafeImageFetcher"/>), then kept for 15 min in the plugin's disk cache. No direct fallback to
/// the publisher host (RS-F2): on failure, no image, a new attempt at the next refresh. A failure
/// is never cached. Discovered through <c>GetExports</c> (ADR-001 §3), active for a channel item thanks to
/// <c>IDisableMediaSourceDisplay</c> on the channel (VERIFIED L0.5).
/// </summary>
public sealed class OdyseeImageProvider : IDynamicImageProvider
{
    /// <summary>Width requested from the resizer (VERIFIED L0.5: <c>s:390:220</c>).</summary>
    public const int ThumbnailWidth = 390;

    /// <summary>Height requested from the resizer.</summary>
    public const int ThumbnailHeight = 220;

    private readonly OdyseeItemLookup _lookup;
    private readonly IItemIdentityVerifier _verifier;
    private readonly ThumbnailUrlCache _thumbnails;
    private readonly IOdyseeCatalogApi _catalog;
    private readonly IOdyseeThumbnailUrlBuilder _urlBuilder;
    private readonly SafeImageFetcher _fetcher;
    private readonly DiskCache _cache;
    private readonly ILogger<OdyseeImageProvider> _logger;
    private readonly IOdyseeSettings? _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeImageProvider"/> class.
    /// </summary>
    /// <param name="lookup">Odysee channels of the plugin (Id and scope of the slots).</param>
    /// <param name="verifier">Identity verification (HMAC).</param>
    /// <param name="thumbnails">Known thumbnail URLs.</param>
    /// <param name="catalog">Odysee catalog (fallback: <c>claim_search claim_ids</c>, without a stream call).</param>
    /// <param name="urlBuilder">Resizer URL builder.</param>
    /// <param name="fetcher">Anti-SSRF image fetcher.</param>
    /// <param name="cache">Disk cache.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="settings">Settings (master switch, thumbnail duration).</param>
    public OdyseeImageProvider(
        OdyseeItemLookup lookup,
        IItemIdentityVerifier verifier,
        ThumbnailUrlCache thumbnails,
        IOdyseeCatalogApi catalog,
        IOdyseeThumbnailUrlBuilder urlBuilder,
        SafeImageFetcher fetcher,
        DiskCache cache,
        ILogger<OdyseeImageProvider> logger,
        IOdyseeSettings? settings = null)
    {
        _settings = settings;
        _lookup = lookup;
        _verifier = verifier;
        _thumbnails = thumbnails;
        _catalog = catalog;
        _urlBuilder = urlBuilder;
        _fetcher = fetcher;
        _cache = cache;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Odysee";

    /// <inheritdoc />
    /// <remarks>
    /// No input-output: item of a private channel of the plugin, not a folder, whose external Id is authentic for the
    /// scope of its slot (HMAC).
    /// </remarks>
    public bool Supports(BaseItem item)
        => item is not null
           && (_settings?.Enabled ?? true)
           && IsAuthentic(item, out _);

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedImages(BaseItem item) => new[] { ImageType.Primary };

    /// <inheritdoc />
    public async Task<DynamicImageResponse> GetImage(BaseItem item, ImageType type, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        var none = new DynamicImageResponse { HasImage = false };
        if (type != ImageType.Primary || !IsAuthentic(item, out var claimId))
        {
            return none;
        }

        try
        {
            var key = claimId + ":" + ThumbnailWidth + "x" + ThumbnailHeight;
            var entry = await _cache.GetOrAddAsync(
                CacheNamespace.Images,
                key,
                ct => FetchAsync(claimId!, ct),
                _settings?.ThumbnailTtl ?? DiskCache.ThumbnailTtl,
                cancellationToken).ConfigureAwait(false);
            if (entry is null)
            {
                return none;
            }

            var response = new DynamicImageResponse
            {
                HasImage = true,
                Stream = new MemoryStream(entry.Content.ToArray(), writable: false),
                Protocol = MediaProtocol.Http,
            };
            response.SetFormatFromMimeType(entry.ContentType);
            return response;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Odysee thumbnail unavailable ({ErrorType})", ex.GetType().Name);
            return none;
        }
    }

    private async Task<DiskCacheEntry?> FetchAsync(string claimId, CancellationToken cancellationToken)
    {
        var source = await ResolveThumbnailAsync(claimId, cancellationToken).ConfigureAwait(false);
        if (source is null || _urlBuilder.Build(source, ThumbnailWidth, ThumbnailHeight) is not { } resized)
        {
            return null;
        }

        // Only path: the Odysee resizer. The publisher URL is never called directly (RS-F2).
        var result = await _fetcher.FetchAsync(resized.AbsoluteUri, cancellationToken).ConfigureAwait(false);
        return result.IsSuccess && result.ContentType is { } contentType
            ? new DiskCacheEntry(result.Content, contentType)
            : null;
    }

    private async Task<Uri?> ResolveThumbnailAsync(string claimId, CancellationToken cancellationToken)
    {
        if (!_thumbnails.TryGet(claimId, out var url) || url is null)
        {
            var claims = await _catalog.SearchClaimsAsync(
                new ClaimQuery { Order = ClaimOrder.AsRequested, ClaimIds = new[] { claimId }, PageSize = 1, FreeOnly = false },
                cancellationToken).ConfigureAwait(false);
            url = claims.Count > 0 && string.Equals(claims[0].ClaimId, claimId, StringComparison.Ordinal)
                ? claims[0].Value?.Thumbnail?.Url
                : null;
            _thumbnails.Remember(claimId, url);
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri : null;
    }

    /// <summary>
    /// Video: claim_id from <c>ProviderIds[Odysee]</c> and the scope's video external Id. Folder: only the folder
    /// of a channel (v0.2.0 step B), claim_id from <c>ProviderIds[OdyseeChannel]</c> and the scope's channel-folder external Id.
    /// The channel thumbnail goes through the same path (Odysee resizer, anti-SSRF fetcher).
    /// </summary>
    private bool IsAuthentic(BaseItem item, out string? claimId)
    {
        claimId = null;
        if (!_lookup.IsOdyseeChannel(item.ChannelId) || _lookup.ScopeOf(item) is not { } scope)
        {
            return false;
        }

        return item.IsFolder
            ? item.ProviderIds.TryGetValue(OdyseeConstants.ChannelProviderKey, out claimId) && _verifier.IsAuthenticChannelFolder(item.ExternalId, claimId, scope)
            : item.ProviderIds.TryGetValue(OdyseeConstants.ChannelName, out claimId) && _verifier.IsAuthentic(item.ExternalId, claimId, scope);
    }
}
