using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Configuration;
using Jellyfin.Plugin.Odysee.Domain;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Model.Channels;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Host operations for the favorites (Jellyfin heart) of channel folders: the plugin creates NO parallel favorites
/// system, it reads <c>IUserDataManager</c>.
/// </summary>
public interface IChannelFavoritesHost
{
    /// <summary>Owner of a slot (host tasks without a user).</summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The user, or null.</returns>
    Guid? OwnerOf(int slot);

    /// <summary>Jellyfin heart of a channel folder in the channel of a slot.</summary>
    /// <param name="slot">Slot.</param>
    /// <param name="owner">Owner.</param>
    /// <param name="folderExternalId">External Id of the folder.</param>
    /// <returns>The value, or null if the folder (or the user) does not exist in the database.</returns>
    bool? IsFavorite(int slot, Guid owner, string folderExternalId);

    /// <summary>
    /// Copies a heart saved on the folder of a channel onto its channel playlist, or the other way round (v0.4.1), so
    /// that both carry the same heart. A heart set on the playlist creates the channel folder first if needed (no Odysee
    /// call), so the subscription outlives the playlist (deleted 1 h after its last use).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="owner">Owner.</param>
    /// <param name="folderExternalId">External Id of the channel folder.</param>
    /// <param name="fromPlaylist">True if the heart was saved on the channel playlist.</param>
    /// <param name="favorite">Saved heart.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>True if the other item was updated.</returns>
    Task<bool> MirrorFavoriteAsync(int slot, Guid owner, string folderExternalId, bool fromPlaylist, bool favorite, CancellationToken cancellationToken);
}

/// <summary>
/// "Channels" and "Subscriptions" folders, channel folder and "Found channels" sub-folder of a private channel
/// (v0.2.0 step B, ADR-002 §10). A channel is an ordinary folder (<see cref="ChannelFolderType.Container"/>, never
/// <c>MusicArtist</c>: spike S5), with external Id <c>HMAC(identity key, scope, "channel:" + claim_id)</c>, named by
/// its cleaned title, with the claim_id in <c>ProviderIds[OdyseeChannel]</c>. Its content: its latest free videos
/// (<see cref="FolderCatalog.GetChannelVideosAsync"/>).
/// </summary>
public sealed class CreatorFolders
{
    /// <summary>Maximum number of channel sub-folders in « Subscriptions » (sorted by name, then bounded).</summary>
    public const int MaxSubscriptionFolders = FolderCatalog.MaxSubscribedChannels;

    private readonly ChannelRegistries _registries;
    private readonly FolderCatalog _catalog;
    private readonly ChannelCatalog _channels;
    private readonly IItemIdentityProvider _identity;
    private readonly IChannelFavoritesHost _favorites;
    private readonly ISearchClaimSource _searches;
    private readonly TimeProvider _time;
    private readonly IOdyseeSettings? _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="CreatorFolders"/> class.
    /// </summary>
    /// <param name="registries">Channel registries.</param>
    /// <param name="catalog">Video catalog.</param>
    /// <param name="channels">Channel catalog.</param>
    /// <param name="identity">Item identity.</param>
    /// <param name="favorites">Jellyfin favorites.</param>
    /// <param name="searches">Live searches (found channels).</param>
    /// <param name="time">Clock.</param>
    /// <param name="settings">Settings (language of the folder names; null: English).</param>
    public CreatorFolders(
        ChannelRegistries registries,
        FolderCatalog catalog,
        ChannelCatalog channels,
        IItemIdentityProvider identity,
        IChannelFavoritesHost favorites,
        ISearchClaimSource searches,
        TimeProvider time,
        IOdyseeSettings? settings = null)
    {
        _settings = settings;
        _registries = registries;
        _catalog = catalog;
        _channels = channels;
        _identity = identity;
        _favorites = favorites;
        _searches = searches;
        _time = time;
    }

    /// <summary>
    /// External Id of the folder of a channel in a scope.
    /// </summary>
    /// <param name="scope">Slot scope.</param>
    /// <param name="channelClaimId">claim_id of the channel.</param>
    /// <returns>The external Id.</returns>
    public string CreatorFolderId(string scope, string channelClaimId)
        => _identity.GetSlotFolderExternalId(scope, ItemIdentity.CreatorFolderKey(channelClaimId));

    /// <summary>
    /// External Id of the sub-folder of a hearted channel in « Subscriptions » (distinct from its folder in « Channels »).
    /// </summary>
    /// <param name="scope">Slot scope.</param>
    /// <param name="channelClaimId">Channel claim_id.</param>
    /// <returns>The external Id.</returns>
    public string SubscriptionFolderId(string scope, string channelClaimId)
        => _identity.GetSlotFolderExternalId(scope, ItemIdentity.SubscriptionFolderKey(channelClaimId));

    /// <summary>
    /// External Id of the "Found channels" sub-folder.
    /// </summary>
    /// <param name="scope">Scope.</param>
    /// <returns>The external Id.</returns>
    public string FoundFolderId(string scope) => _identity.GetSlotFolderExternalId(scope, ItemIdentity.FoundChannelsFolderKey);

    /// <summary>
    /// Records the signing channels of videos listed in the channel of a slot.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="entries">Listed entries.</param>
    public void Observe(int slot, IReadOnlyList<CatalogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var registry = _registries.For(slot);
        var now = _time.GetUtcNow();
        foreach (var channel in entries.Select(e => e.Claim.SigningChannel))
        {
            if (channel is not null && ClaimAccessGuard.IsClaimId(channel.ClaimId))
            {
                registry.Touch(channel.ClaimId!, string.IsNullOrWhiteSpace(channel.Value?.Title) ? channel.Name : channel.Value!.Title, now);
            }
        }

        _channels.RememberSigningThumbnails(entries);
    }

    /// <summary>
    /// Records channels found by a search.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="found">Channels retained by the guard.</param>
    public void ObserveChannels(int slot, IEnumerable<ChannelCandidate> found)
    {
        ArgumentNullException.ThrowIfNull(found);
        var registry = _registries.For(slot);
        var now = _time.GetUtcNow();
        foreach (var channel in found)
        {
            registry.Touch(channel.ClaimId, channel.RawTitle, now);
        }
    }

    /// <summary>Persists the registry of a slot.</summary>
    /// <param name="slot">Slot.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>A task.</returns>
    public Task FlushAsync(int slot, CancellationToken cancellationToken) => _registries.For(slot).FlushAsync(cancellationToken);

    /// <summary>
    /// Content of the "Channels" folder: registry only, no Odysee call.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="scope">Scope.</param>
    /// <returns>The channel folders.</returns>
    public List<ChannelItemInfo> ListCreators(int slot, string scope)
        => _registries.For(slot).Channels.Select(c => ToFolder(CreatorFolderId(scope, c.ClaimId), c.ClaimId, c.Title)).ToList();

    /// <summary>
    /// Content of the "Found channels" sub-folder: channels of the live searches of the slot (memory only).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="scope">Scope.</param>
    /// <returns>The channel folders.</returns>
    public List<ChannelItemInfo> ListFound(int slot, string scope)
    {
        var registry = _registries.For(slot);
        return _searches.ChannelsForSlot(slot)
            .Select(c => ToFolder(CreatorFolderId(scope, c.ClaimId), c.ClaimId, registry.Find(c.ClaimId)?.Title ?? c.RawTitle))
            .ToList();
    }

    /// <summary>
    /// Channel playlists to show for the channels found by a channel-only search (v0.4.1): same name and external Id as
    /// their folder under "Found channels".
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="scope">Scope.</param>
    /// <param name="found">Channels found, in relevance order.</param>
    /// <returns>The requests.</returns>
    public IReadOnlyList<ChannelPlaylistRequest> PlaylistRequests(int slot, string scope, IReadOnlyList<ChannelCandidate> found)
    {
        ArgumentNullException.ThrowIfNull(found);
        var registry = _registries.For(slot);
        return found
            .Select(c => (c.ClaimId, Folder: ToFolder(CreatorFolderId(scope, c.ClaimId), c.ClaimId, registry.Find(c.ClaimId)?.Title ?? c.RawTitle)))
            .Select(c => new ChannelPlaylistRequest(c.ClaimId, c.Folder.Name, c.Folder.Id))
            .ToList();
    }

    /// <summary>
    /// Item of the "Found channels" sub-folder (always present in "Search", even when empty: never evicted).
    /// </summary>
    /// <param name="scope">Scope.</param>
    /// <returns>The folder.</returns>
    public ChannelItemInfo FoundFolder(string scope) => new()
    {
        Id = FoundFolderId(scope),
        Name = PluginText.Get(_settings?.Language, TextKey.FoundChannels),
        Type = ChannelItemType.Folder,
        FolderType = ChannelFolderType.Container,
    };

    /// <summary>
    /// Finds the channel of a folder external Id (registry and live searches of the slot only).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="scope">Scope.</param>
    /// <param name="folderId">Requested external Id.</param>
    /// <returns>The channel claim_id, or null.</returns>
    public string? ResolveCreator(int slot, string scope, string folderId)
    {
        if (string.IsNullOrEmpty(folderId))
        {
            return null;
        }

        var candidates = _registries.For(slot).Channels.Select(c => c.ClaimId)
            .Concat(_searches.ChannelsForSlot(slot).Select(c => c.ClaimId))
            .Distinct(StringComparer.Ordinal);
        foreach (var id in candidates)
        {
            if (string.Equals(folderId, CreatorFolderId(scope, id), StringComparison.Ordinal))
            {
                return id;
            }
        }

        return null;
    }

    /// <summary>
    /// Latest free videos of a channel.
    /// </summary>
    /// <param name="channelClaimId">claim_id of the channel.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The retained claims.</returns>
    public Task<IReadOnlyList<CatalogEntry>> GetCreatorVideosAsync(string channelClaimId, CancellationToken cancellationToken)
        => _catalog.GetChannelVideosAsync(new[] { channelClaimId }, OdyseeConstants.FolderItemCount, cancellationToken);

    /// <summary>
    /// Owner of a slot (host listings without a user).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The user, or null.</returns>
    public Guid? OwnerOf(int slot) => _favorites.OwnerOf(slot);

    /// <summary>
    /// Refreshes the mirror of the owner's Jellyfin hearts on the known channels (a folder absent from the database
    /// keeps its last known value), then returns the favorites.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="scope">Scope.</param>
    /// <param name="owner">Owner.</param>
    /// <returns>The claim_ids of the favorite channels, sorted.</returns>
    public IReadOnlyList<string> SyncFavorites(int slot, string scope, Guid owner)
    {
        var registry = _registries.For(slot);
        foreach (var channel in registry.Channels)
        {
            if (_favorites.IsFavorite(slot, owner, CreatorFolderId(scope, channel.ClaimId)) is bool favorite)
            {
                registry.SetFavorite(channel.ClaimId, favorite);
            }
        }

        return registry.Favorites;
    }

    /// <summary>
    /// Content of « Subscriptions » (v0.3.0): one sub-folder per channel hearted by the owner (Jellyfin heart on the
    /// channel folder, read through the host), sorted by name, at most <see cref="MaxSubscriptionFolders"/>. No Odysee
    /// call: each sub-folder lists its own videos when opened.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="scope">Scope.</param>
    /// <param name="owner">Owner.</param>
    /// <returns>The sub-folders.</returns>
    public List<ChannelItemInfo> ListSubscriptions(int slot, string scope, Guid owner)
    {
        var registry = _registries.For(slot);
        return SyncFavorites(slot, scope, owner)
            .Select(id => ToFolder(SubscriptionFolderId(scope, id), id, registry.Find(id)?.Title))
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => f.Id, StringComparer.Ordinal)
            .Take(MaxSubscriptionFolders)
            .ToList();
    }

    /// <summary>
    /// Finds the hearted channel of a « Subscriptions » sub-folder Id (current reflection of the hearts of the slot only:
    /// a channel whose heart was removed no longer resolves).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="scope">Scope.</param>
    /// <param name="folderId">Requested external Id.</param>
    /// <returns>The channel claim_id, or null.</returns>
    public string? ResolveSubscription(int slot, string scope, string folderId)
    {
        if (string.IsNullOrEmpty(folderId))
        {
            return null;
        }

        foreach (var id in _registries.For(slot).Favorites)
        {
            if (string.Equals(folderId, SubscriptionFolderId(scope, id), StringComparison.Ordinal))
            {
                return id;
            }
        }

        return null;
    }

    /// <summary>
    /// Indicates whether an external Id is that of the authentic folder of a channel in the slot (never a
    /// « Subscriptions » sub-folder).
    /// </summary>
    /// <param name="scope">Current scope.</param>
    /// <param name="channelClaimId">claim_id read from <c>ProviderIds</c>.</param>
    /// <param name="externalId">External Id of the item.</param>
    /// <returns>True if authentic.</returns>
    public bool IsCreatorFolder(string scope, string? channelClaimId, string? externalId)
        => ClaimAccessGuard.IsClaimId(channelClaimId) && !string.IsNullOrEmpty(externalId)
            && string.Equals(externalId, CreatorFolderId(scope, channelClaimId!), StringComparison.Ordinal);

    /// <summary>
    /// Mirrors a heart saved by Jellyfin on an authentic channel folder of the slot.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="scope">Current scope.</param>
    /// <param name="channelClaimId">claim_id read from <c>ProviderIds</c>.</param>
    /// <param name="externalId">External Id of the item.</param>
    /// <param name="name">Display name of the folder (already cleaned title), if the channel left the registry.</param>
    /// <param name="favorite">Heart.</param>
    /// <returns>True if the mirror changed ("Subscriptions" must be re-read).</returns>
    public bool OnFavoriteSaved(int slot, string scope, string? channelClaimId, string? externalId, string? name, bool favorite)
    {
        if (!IsCreatorFolder(scope, channelClaimId, externalId))
        {
            return false;
        }

        var registry = _registries.For(slot);
        if (registry.Find(channelClaimId!) is null)
        {
            registry.Touch(channelClaimId!, name, _time.GetUtcNow());
        }

        return registry.SetFavorite(channelClaimId!, favorite);
    }

    private ChannelItemInfo ToFolder(string externalId, string claimId, string? title)
    {
        var name = TextSanitizer.SanitizeLine(title, ChannelRegistry.MaxTitleLength);
        return new ChannelItemInfo
        {
            Id = externalId,
            Name = name.Length > 0 ? name : PluginText.Get(_settings?.Language, TextKey.UntitledChannel),
            Type = ChannelItemType.Folder,
            FolderType = ChannelFolderType.Container,

            // ImageUrl never set (ADR-005 §1): thumbnail served by OdyseeImageProvider after verification.
            ProviderIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [OdyseeConstants.ChannelProviderKey] = claimId },
        };
    }
}
