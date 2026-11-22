// PROTOTYPE phase 0, modified for the L0 experiments (phase 3): dynamic source (L0.1), no ImageUrl (L0.5),
// IDisableMediaSourceDisplay (L0.5), retention folder (L0.6), relay address (L0.10). Throwaway.
#pragma warning disable CA1848, CA2254
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.L0;
using Jellyfin.Plugin.Odysee.Odysee;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Canal « Odysee » : dossiers Tendances et Récents ; dossiers cachés « search:&lt;terme&gt; » et « retention:&lt;n&gt; ».
/// </summary>
public sealed class OdyseeChannel : IChannel, IRequiresMediaInfoCallback, IDisableMediaSourceDisplay
{
    /// <summary>Identifiant du dossier Tendances.</summary>
    public const string TrendingFolderId = "trending";

    /// <summary>Identifiant du dossier Récents.</summary>
    public const string RecentFolderId = "recent";

    /// <summary>Préfixe des dossiers de recherche (jamais listés à la racine).</summary>
    public const string SearchFolderPrefix = "search:";

    private readonly IOdyseeClient _client;
    private readonly IOdyseeSettings _settings;
    private readonly L0Runtime _runtime;
    private readonly L0RelayAddress _relayAddress;
    private readonly L0RetentionRegistry _retention;
    private readonly IHttpContextAccessor _http;
    private readonly ILogger<OdyseeChannel> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeChannel"/> class.
    /// </summary>
    /// <param name="client">Client Odysee.</param>
    /// <param name="settings">Réglages.</param>
    /// <param name="runtime">État L0.</param>
    /// <param name="relayAddress">Adresse du relais.</param>
    /// <param name="retention">Registre de conservation.</param>
    /// <param name="http">Contexte HTTP (journal L0 uniquement).</param>
    /// <param name="logger">Journal.</param>
    public OdyseeChannel(IOdyseeClient client, IOdyseeSettings settings, L0Runtime runtime, L0RelayAddress relayAddress, L0RetentionRegistry retention, IHttpContextAccessor http, ILogger<OdyseeChannel> logger)
    {
        _client = client;
        _settings = settings;
        _runtime = runtime;
        _relayAddress = relayAddress;
        _retention = retention;
        _http = http;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => OdyseeConstants.ChannelName;

    /// <inheritdoc />
    public string Description => "Vidéos gratuites d'Odysee (prototype L0).";

    /// <inheritdoc />
    public string DataVersion => "1-r" + _settings.MediaSourceRevision.ToString(CultureInfo.InvariantCulture)
        + "-b" + (Plugin.Instance?.Configuration.L0DataVersionBump ?? 0).ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public string HomePageUrl => "https://odysee.com";

    /// <inheritdoc />
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    /// <inheritdoc />
    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        ContentTypes = new List<ChannelMediaContentType> { ChannelMediaContentType.Clip },
        MediaTypes = new List<ChannelMediaType> { ChannelMediaType.Video },
        MaxPageSize = OdyseeConstants.FolderItemCount,
        SupportsContentDownloading = false,
        SupportsSortOrderToggle = false,
        DefaultSortFields = new List<ChannelItemSortField>(),
    };

    /// <inheritdoc />
    public bool IsEnabledFor(string userId) => true;

    /// <inheritdoc />
    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var folderId = query.FolderId;
        _logger.LogInformation("L0-CHANNEL GetChannelItems folder={Folder} user={User}", folderId ?? "(root)", query.UserId);

        if (string.IsNullOrEmpty(folderId))
        {
            return RootFolders();
        }

        IReadOnlyList<OdyseeClaim> claims;
        var excluded = L0Runtime.ExcludedClaims();
        if (string.Equals(folderId, TrendingFolderId, StringComparison.Ordinal))
        {
            claims = (await _client.GetTrendingAsync(OdyseeConstants.FolderItemCount, cancellationToken).ConfigureAwait(false))
                .Where(c => c.ClaimId is null || !excluded.Contains(c.ClaimId)).ToList();
        }
        else if (string.Equals(folderId, RecentFolderId, StringComparison.Ordinal))
        {
            claims = (await _client.GetRecentAsync(OdyseeConstants.FolderItemCount, cancellationToken).ConfigureAwait(false))
                .Where(c => c.ClaimId is null || !excluded.Contains(c.ClaimId)).ToList();
        }
        else if (folderId.StartsWith(SearchFolderPrefix, StringComparison.Ordinal) && folderId.Length > SearchFolderPrefix.Length)
        {
            claims = await _client.SearchAsync(folderId[SearchFolderPrefix.Length..], OdyseeConstants.FolderItemCount, cancellationToken).ConfigureAwait(false);
        }
        else if (folderId.StartsWith(L0RetentionRegistry.Prefix, StringComparison.Ordinal))
        {
            claims = await RetentionClaimsAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            return new ChannelItemResult { Items = Array.Empty<ChannelItemInfo>(), TotalRecordCount = 0 };
        }

        var items = MapClaims(claims);
        _logger.LogInformation("L0-CHANNEL folder {Folder} -> {Count} items", folderId.StartsWith(SearchFolderPrefix, StringComparison.Ordinal) ? "search" : folderId, items.Count);
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    /// <summary>
    /// L0.1: dynamic source. NO network call here (no RSS, no probe): codec assumed h264/aac for the experiment.
    /// </summary>
    /// <param name="id">ExternalId (claim id).</param>
    /// <param name="cancellationToken">Jeton.</param>
    /// <returns>One source, or none.</returns>
    public Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        var ctx = _http.HttpContext;
        var n = _runtime.NextCallback();
        _logger.LogInformation(
            "L0-CALLBACK #{N} claim={Claim} request={Method} {Path} client={Client} device={Device}",
            n,
            id,
            ctx?.Request.Method,
            ctx?.Request.Path.Value,
            ctx?.User.FindFirst("Jellyfin-Client")?.Value,
            ctx?.User.FindFirst("Jellyfin-Device")?.Value);

        if (!ClaimAccessGuard.IsClaimId(id))
        {
            return Task.FromResult<IEnumerable<MediaSourceInfo>>(Array.Empty<MediaSourceInfo>());
        }

        _runtime.Claims.TryGetValue(id, out var claim);
        var video = claim?.Value?.Video;
        long? runTime = video?.Duration is long s && s > 0 ? TimeSpan.FromSeconds(s).Ticks : null;
        var source = new MediaSourceInfo
        {
            Path = _relayAddress.Compute() + "/Odysee/Relay/" + id,
            Protocol = MediaProtocol.Http,
            IsRemote = false,
            Container = "mp4",
            Size = claim?.Value?.Source?.Size,
            RunTimeTicks = runTime,
            Name = claim?.Value?.Title,
            Type = MediaSourceType.Default,
            SupportsDirectPlay = true,
            SupportsDirectStream = false,
            SupportsTranscoding = false,
            SupportsProbing = false,
            RequiresOpening = false,
            RequiresClosing = false,
            IsInfiniteStream = false,
            RequiredHttpHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["User-Agent"] = _runtime.Marker },
            MediaStreams = new List<MediaStream>
            {
                new() { Type = MediaStreamType.Video, Index = 0, IsDefault = true, Codec = _settings.AssumedVideoCodec ?? "h264", Width = video?.Width is > 0 ? video.Width : null, Height = video?.Height is > 0 ? video.Height : null },
                new() { Type = MediaStreamType.Audio, Index = 1, IsDefault = true, Codec = _settings.AssumedAudioCodec ?? "aac" },
            },
        };
        return Task.FromResult<IEnumerable<MediaSourceInfo>>(new[] { source });
    }

    /// <inheritdoc />
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
        => Task.FromResult(new DynamicImageResponse { HasImage = false });

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();

    internal List<ChannelItemInfo> MapClaims(IReadOnlyList<OdyseeClaim> claims)
    {
        var codecs = new DeclaredCodecs(_settings.AssumedVideoCodec, _settings.AssumedAudioCodec);
        var now = DateTimeOffset.UtcNow;

        var list = new List<ChannelItemInfo>();
        foreach (var c in claims.Where(c => ClaimAccessGuard.Evaluate(c, now).IsAllowed))
        {
            _runtime.Claims[c.ClaimId!] = c;
            var item = ClaimMapper.ToChannelItem(c, "http://unused.invalid/", codecs, 0);
            item.MediaSources = new List<MediaSourceInfo>(); // L0.1: dynamic model, nothing static
            item.ImageUrl = null; // L0.5: no external URL handed to Jellyfin (E1)
            list.Add(item);
        }

        return list;
    }

    private async Task<IReadOnlyList<OdyseeClaim>> RetentionClaimsAsync(CancellationToken cancellationToken)
    {
        var lm = BaseItem.LibraryManager; // L0 shortcut (avoids a DI cycle ChannelManager -> IChannel -> ILibraryManager)
        var folderId = L0RetentionRegistry.FolderId(lm);
        var result = new List<OdyseeClaim>();
        foreach (var claimId in _retention.Claims)
        {
            var existing = lm.GetItemById(L0RetentionRegistry.ItemIdForClaim(lm, claimId));
            var include = existing is null || existing.ParentId.Equals(folderId);
            _logger.LogInformation(
                "L0-CHANNEL retention candidate {Claim}: inDb={InDb} parent={Parent} include={Include}",
                claimId,
                existing is not null,
                existing?.ParentId,
                include);
            if (!include)
            {
                continue;
            }

            var claim = await _client.GetClaimByIdAsync(claimId, TimeSpan.FromMinutes(5), cancellationToken).ConfigureAwait(false);
            if (claim is not null)
            {
                result.Add(claim);
            }
        }

        return result;
    }

    private static ChannelItemResult RootFolders() => new()
    {
        Items = new List<ChannelItemInfo>
        {
            new() { Id = TrendingFolderId, Name = "Tendances", Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Container },
            new() { Id = RecentFolderId, Name = "Récents", Type = ChannelItemType.Folder, FolderType = ChannelFolderType.Container },
        },
        TotalRecordCount = 2,
    };
}
