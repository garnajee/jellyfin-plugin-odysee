using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Playback;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// PRIVATE Odysee channel of a slot (ADR-002 §9): the plugin registers <see cref="ItemIdentity.MaxSlots"/>
/// instances, each visible only to the user assigned to its slot (<see cref="IsEnabledFor"/>, filter of
/// <c>ChannelManager.GetChannelsInternalAsync</c> L219-237, v12.4). Root: Subscriptions, Channels, Trending and Recent (each can be hidden, v0.4.0),
/// Search, Kept. All external Ids (fixed folders included) are HMACs of the slot scope
/// (slot + assignment generation): not computable, never inherited by a new occupant.
/// <para>
/// Guard: a listing requested on behalf of another user throws an exception (never an empty list, which would cause
/// the owner's items to be purged, <c>ChannelManager.cs</c> L755-776); <see cref="IHasCacheKey"/> separates the 3 h
/// listing cache per user and per slot epoch (spike v0.2 S2).
/// </para>
/// It implements <see cref="IDisableMediaSourceDisplay"/> (dynamic image provider, ADR-005 §1) and
/// <see cref="IRequiresMediaInfoCallback"/> (dynamic source, ADR-003 §2), never <c>ISupportsMediaProbe</c>.
/// </summary>
public sealed class OdyseeChannel : IChannel, IHasCacheKey, IDisableMediaSourceDisplay, IRequiresMediaInfoCallback
{
    private readonly int _slot;
    private readonly FolderCatalog _catalog;
    private readonly RetentionCatalog _retention;
    private readonly ISearchClaimSource _searches;
    private readonly DynamicSourceFactory _sources;
    private readonly CatalogItemMapper _mapper;
    private readonly IOdyseeSettings _settings;
    private readonly IItemIdentityProvider _identity;
    private readonly UserSlotStore _slots;
    private readonly ILogger<OdyseeChannel> _logger;
    private readonly CreatorFolders? _creators;
    private readonly SlotAssignment? _assignment;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeChannel"/> class.
    /// </summary>
    /// <param name="slot">Slot (0 to 31).</param>
    /// <param name="catalog">Content of the folders (trending, recent).</param>
    /// <param name="retention">Content of the Kept folder.</param>
    /// <param name="searches">In-memory search results.</param>
    /// <param name="sources">Factory of the dynamic source.</param>
    /// <param name="settings">Settings.</param>
    /// <param name="identity">Item identity.</param>
    /// <param name="slots">Slots.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="timeProvider">Clock (null = system).</param>
    /// <param name="creators">Channel folders, "Subscriptions" (null: empty folders, step A tests).</param>
    /// <param name="assignment">Slot assignment (null: no assignment, only an existing slot
    /// opens the channel).</param>
    public OdyseeChannel(
        int slot,
        FolderCatalog catalog,
        RetentionCatalog retention,
        ISearchClaimSource searches,
        DynamicSourceFactory sources,
        IOdyseeSettings settings,
        IItemIdentityProvider identity,
        UserSlotStore slots,
        ILogger<OdyseeChannel> logger,
        TimeProvider? timeProvider = null,
        CreatorFolders? creators = null,
        SlotAssignment? assignment = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, ItemIdentity.MaxSlots);
        _slot = slot;
        _identity = identity;
        _catalog = catalog;
        _retention = retention;
        _searches = searches;
        _sources = sources;
        _settings = settings;
        _slots = slots;
        _mapper = new CatalogItemMapper(identity, settings, timeProvider);
        _logger = logger;
        _creators = creators;
        _assignment = assignment;
    }

    /// <summary>Gets the slot of the channel.</summary>
    public int Slot => _slot;

    /// <inheritdoc />
    /// <remarks>Opaque provider name (<c>odysee-&lt;hex&gt;</c>), never the display name "Odysee" (spike S1).</remarks>
    public string Name => _slots.ProviderName(_slot);

    /// <inheritdoc />
    /// <remarks>Copied to the channel entity at every refresh (<c>ChannelManager.cs</c> L500, v12.4).</remarks>
    public string Description => PluginText.Get(_settings.Language, TextKey.ChannelDescription);

    /// <inheritdoc />
    /// <remarks>
    /// Changes the path of ChannelManager's 3 h file cache at every format change. "8-&lt;language&gt;-&lt;epoch&gt;": one
    /// sub-folder per hearted channel in "Subscriptions"; the language and the language epoch are part of the version
    /// (v0.3.0), so EVERY language change reads every folder again and the host renames the container folders
    /// (<c>ChannelManager.cs</c> L1044-1051, v12.4), Ids unchanged. The epoch matters when going back to a language
    /// used less than 3 h ago: with the language alone, the host would find the old listing file still fresh, return
    /// it without calling the plugin (L806-822) and never rename the folders (container validation, D2).
    /// "9-&lt;language&gt;-&lt;epoch&gt;-&lt;folder epoch&gt;" (v0.4.0): the folder epoch changes whenever "Trending" or "Recent"
    /// is shown or hidden, so the root is listed again at once (the host deletes a hidden folder, Ids unchanged).
    /// "7": no more rating (v0.3.0, A4 revoked). "6": channels,
    /// subscriptions, channel name in the description (v0.2.0 step B). "5": private channels (v0.2.0). "4": dynamic source (batch L7). "3-": cleaned fields (batch L4). "2-": keyed external Ids.
    /// </remarks>
    public string DataVersion => "9-" + _settings.Language
        + "-" + _settings.LanguageEpoch.ToString(CultureInfo.InvariantCulture)
        + "-" + _settings.FolderEpoch.ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public string HomePageUrl => "https://odysee.com";

    /// <inheritdoc />
    /// <remarks>
    /// <see cref="ChannelParentalRating.GeneralAudience"/> maps to a null <c>OfficialRating</c> on the channel entity
    /// (<c>ChannelManager.GetOfficialRating</c>, L523-532, v12.4): the channel is unrated since v0.3.0 (A4 revoked).
    /// </remarks>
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

    /// <summary>
    /// Logical key of a fixed folder (part of its external Id: never change it).
    /// </summary>
    /// <param name="folder">Folder.</param>
    /// <returns>The key.</returns>
    public static string FolderKey(PrivateFolder folder) => folder switch
    {
        PrivateFolder.Subscriptions => "subscriptions",
        PrivateFolder.Creators => "creators",
        PrivateFolder.Trending => "trending",
        PrivateFolder.Recent => "recent",
        PrivateFolder.Search => "search",
        PrivateFolder.Kept => "kept",
        _ => throw new ArgumentOutOfRangeException(nameof(folder)),
    };

    /// <summary>
    /// Display name of a fixed folder (never part of an Id).
    /// </summary>
    /// <param name="folder">Folder.</param>
    /// <param name="language">Language (null: English).</param>
    /// <returns>The name.</returns>
    public static string FolderName(PrivateFolder folder, string? language = null) => PluginText.Get(language, folder switch
    {
        PrivateFolder.Subscriptions => TextKey.FolderSubscriptions,
        PrivateFolder.Creators => TextKey.FolderCreators,
        PrivateFolder.Trending => TextKey.FolderTrending,
        PrivateFolder.Recent => TextKey.FolderRecent,
        PrivateFolder.Search => TextKey.FolderSearch,
        PrivateFolder.Kept => TextKey.FolderKept,
        _ => throw new ArgumentOutOfRangeException(nameof(folder)),
    });

    /// <inheritdoc />
    /// <remarks>
    /// Called on every request and for every channel (spike S3): in-memory dictionary, never an exception (it counts as
    /// "false" on the host side). A user without a slot only gets one through their own interactive request, if they
    /// exist, are not disabled and have access to the channel (<see cref="SlotAssignment"/>, review v0.2 M3); never for an
    /// arbitrary Guid passed by a background task.
    /// </remarks>
    public bool IsEnabledFor(string userId)
    {
        try
        {
            return _settings.Enabled
                && _identity.IsAvailable
                && Guid.TryParse(userId, CultureInfo.InvariantCulture, out var id)
                && id != Guid.Empty
                && (_assignment is not null ? _assignment.SlotFor(id) : _slots.FindSlot(id)) == _slot;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Private Odysee channel: access check failed ({ErrorType})", ex.GetType().Name);
            return false;
        }
    }

    /// <inheritdoc />
    /// <remarks>Listing cache separated per user and per slot epoch (no cache served to another one).</remarks>
    public string GetCacheKey(string? userId)
        => (userId ?? string.Empty) + "-" + _slots.CacheEpoch(_slot).ToString(CultureInfo.InvariantCulture);

    /// <inheritdoc />
    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!_settings.Enabled)
        {
            // General switch off (ADR-006 §1): exception rather than an empty list (which would cause items to be purged).
            throw new InvalidOperationException("Odysee plugin disabled by the administrator.");
        }

        if (!_identity.IsAvailable)
        {
            throw new InvalidOperationException("Odysee identity key unavailable: channel disabled.");
        }

        var scope = _slots.Scope(_slot) ?? throw new InvalidOperationException("Private Odysee channel not assigned.");
        if (query.UserId != Guid.Empty && !_slots.IsOwner(_slot, query.UserId))
        {
            // Guard (spike S2): never an empty list, which would purge the owner's items.
            _logger.LogDebug("Private Odysee channel {Slot}: listing refused (user is not the owner)", _slot);
            throw new InvalidOperationException("Private Odysee channel: access denied.");
        }

        if (string.IsNullOrEmpty(query.FolderId))
        {
            return RootFolders(scope);
        }

        IReadOnlyList<CatalogEntry> claims;
        var prefix = new List<ChannelItemInfo>();
        var folder = Resolve(scope, query.FolderId);
        switch (folder)
        {
            case PrivateFolder.Trending or PrivateFolder.Recent when !IsListed(folder.Value):
                // Hidden by the administrator (v0.4.0): no Odysee call. The host deleted the folder when the root was
                // listed again; a request reaching a stale copy gets an empty list.
                return new ChannelItemResult { Items = Array.Empty<ChannelItemInfo>(), TotalRecordCount = 0 };
            case PrivateFolder.Trending:
                claims = await _catalog.GetTrendingAsync(OdyseeConstants.FolderItemCount, cancellationToken).ConfigureAwait(false);
                break;
            case PrivateFolder.Recent:
                claims = await _catalog.GetRecentAsync(OdyseeConstants.FolderItemCount, cancellationToken).ConfigureAwait(false);
                break;
            case PrivateFolder.Kept:
                claims = await _retention.GetEntriesAsync(_slot, scope, cancellationToken).ConfigureAwait(false);
                break;
            case PrivateFolder.Search:
                // No Odysee call: materialization already retained the claims. After a restart, empty list:
                // the results are purged (watched videos move to Kept). The "Found channels"
                // sub-folder is always present (never purged), even when empty.
                claims = _searches.ClaimsForSlot(_slot);
                if (_creators is not null)
                {
                    prefix.Add(_creators.FoundFolder(scope));
                }

                break;
            case PrivateFolder.Creators:
                // Registry only: no Odysee call.
                return Folders(_creators?.ListCreators(_slot, scope));
            case PrivateFolder.Subscriptions when _creators is not null:
                // One sub-folder per hearted channel (v0.3.0), no Odysee call. Host task without a user: the slot owner
                // (never an empty list, which would purge).
                var owner = query.UserId != Guid.Empty
                    ? query.UserId
                    : _creators.OwnerOf(_slot) ?? throw new InvalidOperationException("Private Odysee channel: owner not found.");
                return Folders(_creators.ListSubscriptions(_slot, scope, owner));
            case null when _creators is not null && string.Equals(query.FolderId, _creators.FoundFolderId(scope), StringComparison.Ordinal):
                return Folders(_creators.ListFound(_slot, scope));
            case null when _creators?.ResolveCreator(_slot, scope, query.FolderId) is { } channelClaimId:
                claims = await _creators.GetCreatorVideosAsync(channelClaimId, cancellationToken).ConfigureAwait(false);
                break;
            case null when _creators?.ResolveSubscription(_slot, scope, query.FolderId) is { } subscribedClaimId:
                claims = await _creators.GetCreatorVideosAsync(subscribedClaimId, cancellationToken).ConfigureAwait(false);
                break;
            default:
                // Unknown folder or one from an earlier generation: empty.
                return new ChannelItemResult { Items = Array.Empty<ChannelItemInfo>(), TotalRecordCount = 0 };
        }

        if (_creators is not null && claims.Count > 0)
        {
            // Channels encountered: recorded in the registry of THIS slot only.
            _creators.Observe(_slot, claims);
            await _creators.FlushAsync(_slot, cancellationToken).ConfigureAwait(false);
        }

        // On an Odysee failure, OdyseeApiException deliberately bubbles up: an empty result would cause ChannelManager
        // to purge the existing items of the folder (deadIds).
        var items = _mapper.Map(claims, scope);
        items.InsertRange(0, prefix);
        _logger.LogDebug("Private Odysee channel {Slot}, folder {Folder}: {Count} items", _slot, folder, items.Count);
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    /// <inheritdoc />
    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken)
        => Task.FromResult(new DynamicImageResponse { HasImage = false });

    /// <inheritdoc />
    public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();

    /// <inheritdoc />
    /// <remarks>
    /// Called without a user by the host, result cached 5 min per external Id (<c>ChannelManager.cs</c>
    /// L404-416, v12.4). No network call without a reservation (ADR-003 §2).
    /// </remarks>
    public Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
        => _sources.GetMediaSourcesAsync(id, cancellationToken);

    private PrivateFolder? Resolve(string scope, string folderId)
    {
        foreach (var folder in Enum.GetValues<PrivateFolder>())
        {
            if (string.Equals(folderId, _identity.GetSlotFolderExternalId(scope, FolderKey(folder)), StringComparison.Ordinal))
            {
                return folder;
            }
        }

        return null;
    }

    /// <summary>
    /// Indicates whether a fixed folder is listed at the root (v0.4.0: "Trending" and "Recent" can be hidden). A hidden
    /// folder disappears from the root, so the host deletes it with its videos; watched ones come back under "Kept".
    /// </summary>
    /// <param name="folder">Folder.</param>
    /// <returns>True if listed.</returns>
    private bool IsListed(PrivateFolder folder) => folder switch
    {
        PrivateFolder.Trending => _settings.ShowTrending,
        PrivateFolder.Recent => _settings.ShowRecent,
        _ => true,
    };

    private static ChannelItemResult Folders(List<ChannelItemInfo>? items)
        => items is null
            ? new ChannelItemResult { Items = Array.Empty<ChannelItemInfo>(), TotalRecordCount = 0 }
            : new ChannelItemResult { Items = items, TotalRecordCount = items.Count };

    private ChannelItemResult RootFolders(string scope)
    {
        var items = new List<ChannelItemInfo>();
        foreach (var folder in Enum.GetValues<PrivateFolder>().Where(IsListed))
        {
            items.Add(new ChannelItemInfo
            {
                Id = _identity.GetSlotFolderExternalId(scope, FolderKey(folder)),
                Name = FolderName(folder, _settings.Language),
                Type = ChannelItemType.Folder,
                FolderType = ChannelFolderType.Container,
            });
        }

        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }
}
