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
/// Miniatures des éléments du canal (ADR-005 §1) : l'URL de l'éditeur n'est jamais remise à Jellyfin
/// (<c>ImageUrl</c> toujours vide, E1). L'image est demandée au redimensionneur d'Odysee, par le récupérateur sûr
/// (<see cref="SafeImageFetcher"/>), puis conservée 15 min dans le cache disque du plugin. Aucun repli direct vers
/// l'hôte de l'éditeur (RS-F2) : en cas d'échec, pas d'image, nouvel essai au rafraîchissement suivant. Un échec
/// n'est jamais mis en cache. Découvert par <c>GetExports</c> (ADR-001 §3), actif pour un élément de canal grâce à
/// <c>IDisableMediaSourceDisplay</c> sur le canal (VÉRIFIÉ L0.5).
/// </summary>
public sealed class OdyseeImageProvider : IDynamicImageProvider
{
    /// <summary>Largeur demandée au redimensionneur (VÉRIFIÉ L0.5 : <c>s:390:220</c>).</summary>
    public const int ThumbnailWidth = 390;

    /// <summary>Hauteur demandée au redimensionneur.</summary>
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
    /// <param name="lookup">Canaux Odysee du plugin (Id et portée des emplacements).</param>
    /// <param name="verifier">Vérification d'identité (HMAC).</param>
    /// <param name="thumbnails">URL de miniatures connues.</param>
    /// <param name="catalog">Catalogue Odysee (repli : <c>claim_search claim_ids</c>, sans appel de flux).</param>
    /// <param name="urlBuilder">Constructeur d'URL du redimensionneur.</param>
    /// <param name="fetcher">Récupérateur d'images anti-SSRF.</param>
    /// <param name="cache">Cache disque.</param>
    /// <param name="logger">Journal.</param>
    /// <param name="settings">Réglages (interrupteur général, durée des miniatures).</param>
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
    /// Aucune entrée-sortie : élément d'un canal privé du plugin, non dossier, dont l'Id externe est authentique pour la
    /// portée de son emplacement (HMAC).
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
            _logger.LogWarning("Miniature Odysee indisponible ({ErrorType})", ex.GetType().Name);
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

        // Seule voie : le redimensionneur d'Odysee. L'URL de l'éditeur n'est jamais appelée directement (RS-F2).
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
    /// Vidéo : claim_id de <c>ProviderIds[Odysee]</c> et Id externe de vidéo de la portée. Dossier : seul le dossier
    /// d'une chaîne (v0.2.0 étape B), claim_id de <c>ProviderIds[OdyseeChannel]</c> et Id externe de dossier de chaîne
    /// de la portée. La miniature de la chaîne passe par la même voie (redimensionneur d'Odysee, récupérateur anti-SSRF).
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
