// PROTOTYPE phase 0
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Playback;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Canal « Odysee » : dossiers Tendances et Récents ; dossiers cachés « search:&lt;terme&gt; » pour la recherche.
/// </summary>
public sealed class OdyseeChannel : IChannel
{
    /// <summary>Identifiant du dossier Tendances.</summary>
    public const string TrendingFolderId = ItemIdentity.TrendingFolderId;

    /// <summary>Identifiant du dossier Récents.</summary>
    public const string RecentFolderId = ItemIdentity.RecentFolderId;

    /// <summary>Préfixe des dossiers de recherche (jamais listés à la racine).</summary>
    public const string SearchFolderPrefix = ItemIdentity.SearchFolderPrefix;

    private readonly IOdyseeClient _client;
    private readonly IServerApplicationHost _appHost;
    private readonly PlayPathBuilder _pathBuilder;
    private readonly IOdyseeSettings _settings;
    private readonly ILogger<OdyseeChannel> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeChannel"/> class.
    /// </summary>
    /// <param name="client">Client Odysee.</param>
    /// <param name="appHost">Hôte serveur (adresse locale).</param>
    /// <param name="pathBuilder">Constructeur d'URL.</param>
    /// <param name="settings">Réglages.</param>
    /// <param name="logger">Journal.</param>
    public OdyseeChannel(IOdyseeClient client, IServerApplicationHost appHost, PlayPathBuilder pathBuilder, IOdyseeSettings settings, ILogger<OdyseeChannel> logger)
    {
        _client = client;
        _appHost = appHost;
        _pathBuilder = pathBuilder;
        _settings = settings;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => OdyseeConstants.ChannelName;

    /// <inheritdoc />
    public string Description => "Vidéos gratuites d'Odysee (prototype phase 0).";

    /// <inheritdoc />
    /// <remarks>Change le chemin du cache fichier de 3 h de ChannelManager quand les codecs déclarés changent.</remarks>
    public string DataVersion => "1-r" + _settings.MediaSourceRevision.ToString(CultureInfo.InvariantCulture);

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

        if (string.IsNullOrEmpty(folderId))
        {
            return RootFolders();
        }

        IReadOnlyList<OdyseeClaim> claims;
        if (string.Equals(folderId, TrendingFolderId, StringComparison.Ordinal))
        {
            claims = await _client.GetTrendingAsync(OdyseeConstants.FolderItemCount, cancellationToken).ConfigureAwait(false);
        }
        else if (string.Equals(folderId, RecentFolderId, StringComparison.Ordinal))
        {
            claims = await _client.GetRecentAsync(OdyseeConstants.FolderItemCount, cancellationToken).ConfigureAwait(false);
        }
        else if (folderId.StartsWith(SearchFolderPrefix, StringComparison.Ordinal) && folderId.Length > SearchFolderPrefix.Length)
        {
            claims = await _client.SearchAsync(folderId[SearchFolderPrefix.Length..], OdyseeConstants.FolderItemCount, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            return new ChannelItemResult { Items = Array.Empty<ChannelItemInfo>(), TotalRecordCount = 0 };
        }

        // En cas d'échec Odysee, OdyseeApiException remonte volontairement : un résultat vide ferait purger
        // les éléments existants du dossier par ChannelManager (deadIds).
        var items = MapClaims(claims);
        _logger.LogDebug("Dossier {Folder} : {Count} éléments", folderId.StartsWith(SearchFolderPrefix, StringComparison.Ordinal) ? "search" : folderId, items.Count);
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    /// <inheritdoc />
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
        => Task.FromResult(new DynamicImageResponse { HasImage = false });

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();

    internal List<ChannelItemInfo> MapClaims(IReadOnlyList<OdyseeClaim> claims)
    {
        var localBase = _appHost.GetLocalApiUrl("127.0.0.1", Uri.UriSchemeHttp, _appHost.HttpPort);
        var codecs = new DeclaredCodecs(_settings.AssumedVideoCodec, _settings.AssumedAudioCodec);
        var revision = _settings.MediaSourceRevision;
        var now = DateTimeOffset.UtcNow;

        return claims
            .Where(c => ClaimAccessGuard.Evaluate(c, now).IsAllowed) // défense en profondeur
            .Select(c => ClaimMapper.ToChannelItem(c, _pathBuilder.BuildRelayPath(localBase, c.ClaimId!), codecs, revision))
            .ToList();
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
