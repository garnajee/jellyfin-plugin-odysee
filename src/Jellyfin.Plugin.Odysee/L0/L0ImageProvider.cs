// L0 EXPERIMENT (phase 3) — throwaway code. ADR-005 §1 IDynamicImageProvider + IDisableMediaSourceDisplay (L0.5).
// Fetches ONLY through Odysee's resizer host (thumbnails.odycdn.com): no editor-controlled URL is fetched directly
// by the NAS, so this experiment does not reopen E1. Not the production SafeImageFetcher.
#pragma warning disable CS1591, SA1600, CA1812, CA1848, CA2254, CA1031, CA2000
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Filters;
using Jellyfin.Plugin.Odysee.Odysee;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.L0;

public sealed class L0ImageProvider : IDynamicImageProvider
{
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private readonly ILibraryManager _libraryManager;
    private readonly IOdyseeClient _client;
    private readonly L0Runtime _runtime;
    private readonly ILogger<L0ImageProvider> _logger;
    private readonly OdyseeItemLookup _lookup;

    public L0ImageProvider(ILibraryManager libraryManager, IOdyseeClient client, L0Runtime runtime, ILogger<L0ImageProvider> logger)
    {
        _libraryManager = libraryManager;
        _client = client;
        _runtime = runtime;
        _logger = logger;
        _lookup = new OdyseeItemLookup(libraryManager);
    }

    public string Name => "Odysee (L0)";

    public bool Supports(BaseItem item)
    {
        var ok = item is not null && item.ChannelId.Equals(_lookup.ChannelId) && !item.IsFolder && ClaimAccessGuard.IsClaimId(item.ExternalId);
        if (ok)
        {
            _logger.LogInformation("L0-IMAGE Supports item={ItemId} -> true", item!.Id);
        }

        return ok;
    }

    public IEnumerable<ImageType> GetSupportedImages(BaseItem item) => new[] { ImageType.Primary };

    public async Task<DynamicImageResponse> GetImage(BaseItem item, ImageType type, CancellationToken cancellationToken)
    {
        _logger.LogInformation("L0-IMAGE GetImage item={ItemId} claim={Claim} type={Type}", item.Id, item.ExternalId, type);
        try
        {
            if (!_runtime.Claims.TryGetValue(item.ExternalId, out var claim))
            {
                claim = await _client.GetClaimByIdAsync(item.ExternalId, TimeSpan.FromHours(1), cancellationToken).ConfigureAwait(false);
            }

            var thumb = claim?.Value?.Thumbnail?.Url;
            if (!Uri.TryCreate(thumb, UriKind.Absolute, out var thumbUri) || thumbUri.Scheme != Uri.UriSchemeHttps)
            {
                _logger.LogInformation("L0-IMAGE no https thumbnail for {Claim}", item.ExternalId);
                return new DynamicImageResponse { HasImage = false };
            }

            var resized = "https://thumbnails.odycdn.com/optimize/s:390:220/quality:85/plain/" + thumbUri.AbsoluteUri;
            using var resp = await Http.GetAsync(resized, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var ctype = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;
            _logger.LogInformation(
                "L0-IMAGE resizer status={Status} type={Type} len={Len} (thumb host={Host})",
                (int)resp.StatusCode,
                ctype,
                resp.Content.Headers.ContentLength,
                thumbUri.Host);
            if (!resp.IsSuccessStatusCode || !ctype.StartsWith("image/", StringComparison.Ordinal) || resp.Content.Headers.ContentLength > 5 * 1024 * 1024)
            {
                return new DynamicImageResponse { HasImage = false };
            }

            var bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var r = new DynamicImageResponse { HasImage = true, Stream = new MemoryStream(bytes), Protocol = MediaBrowser.Model.MediaInfo.MediaProtocol.Http };
            r.SetFormatFromMimeType(ctype);
            return r;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "L0-IMAGE failed for {Claim}", item.ExternalId);
            return new DynamicImageResponse { HasImage = false };
        }
    }
}
