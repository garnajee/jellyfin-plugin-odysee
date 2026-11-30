using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// <see cref="IChannelFavoritesHost"/> on top of the host managers: the heart is read through
/// <c>IUserDataManager.GetUserData(User, BaseItem)</c> (Jellyfin.Controller 12.4.0) on the channel folder, whose
/// Jellyfin Id is the one computed by <see cref="PrivateChannelDirectory.FolderId"/>, and on its channel playlist if any
/// (v0.4.1, <see cref="ChannelPlaylists"/>): both carry the same heart (<see cref="MirrorFavoriteAsync"/>), either one is
/// enough.
/// </summary>
public sealed class ChannelFavoritesHost : IChannelFavoritesHost
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly PrivateChannelDirectory _directory;
    private readonly PrivateChannelLister? _lister;
    private readonly ChannelPlaylists? _playlists;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelFavoritesHost"/> class.
    /// </summary>
    /// <param name="libraryManager">Library.</param>
    /// <param name="userManager">Users.</param>
    /// <param name="userDataManager">User data (heart).</param>
    /// <param name="directory">Private channels.</param>
    /// <param name="lister">Channel listings (creates the channel folder before copying a heart onto it; null: never).</param>
    /// <param name="playlists">Channel playlists (null: none).</param>
    public ChannelFavoritesHost(ILibraryManager libraryManager, IUserManager userManager, IUserDataManager userDataManager, PrivateChannelDirectory directory, PrivateChannelLister? lister = null, ChannelPlaylists? playlists = null)
    {
        _lister = lister;
        _playlists = playlists;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _directory = directory;
    }

    /// <inheritdoc />
    public Guid? OwnerOf(int slot)
        => _userManager.GetUsers().Select(u => u.Id).Where(id => _directory.Slots.IsOwner(slot, id)).Cast<Guid?>().FirstOrDefault();

    /// <inheritdoc />
    public bool? IsFavorite(int slot, Guid owner, string folderExternalId)
    {
        if (!_directory.Slots.IsOwner(slot, owner) || _userManager.GetUserById(owner) is not { } user)
        {
            return null;
        }

        var folder = ChannelFolder(slot, folderExternalId);
        var playlist = Playlist(slot, owner, folderExternalId);
        if (folder is null && playlist is null)
        {
            return null;
        }

        return (folder is not null && (_userDataManager.GetUserData(user, folder)?.IsFavorite ?? false))
            || (playlist is not null && (_userDataManager.GetUserData(user, playlist)?.IsFavorite ?? false));
    }

    /// <inheritdoc />
    public async Task<bool> MirrorFavoriteAsync(int slot, Guid owner, string folderExternalId, bool fromPlaylist, bool favorite, CancellationToken cancellationToken)
    {
        if (!_directory.Slots.IsOwner(slot, owner) || _userManager.GetUserById(owner) is not { } user)
        {
            return false;
        }

        BaseItem? twin;
        if (fromPlaylist)
        {
            twin = ChannelFolder(slot, folderExternalId);
            if (twin is null && favorite && _lister is not null)
            {
                // The channel folder does not exist yet: listing "Channels" (registry only, no Odysee call) creates it,
                // so the heart outlives the playlist.
                await _lister.ListFolderAsync(slot, PrivateFolder.Creators, cancellationToken).ConfigureAwait(false);
                twin = ChannelFolder(slot, folderExternalId);
            }
        }
        else
        {
            twin = Playlist(slot, owner, folderExternalId);
        }

        if (twin is null || _userDataManager.GetUserData(user, twin) is not { } data || data.IsFavorite == favorite)
        {
            return false;
        }

        data.IsFavorite = favorite;
        _userDataManager.SaveUserData(user, twin, data, UserDataSaveReason.UpdateUserRating, cancellationToken);
        return true;
    }

    private Folder? ChannelFolder(int slot, string folderExternalId)
        => _libraryManager.GetItemById(_directory.FolderId(slot, folderExternalId)) is Folder folder
            && _directory.SlotOfChannel(folder.ChannelId) == slot
            && string.Equals(folder.ExternalId, folderExternalId, StringComparison.Ordinal)
                ? folder
                : null;

    private Playlist? Playlist(int slot, Guid owner, string folderExternalId)
        => _playlists?.FindByFolder(slot, folderExternalId) is { } entry && entry.Owner == owner
            && _libraryManager.GetItemById(entry.PlaylistId) is Playlist playlist && playlist.OwnerUserId == owner
                ? playlist
                : null;
}

/// <summary>
/// Tracks the hearts set on channel folders (<c>IUserDataManager.UserDataSaved</c>): mirrored in the registry
/// and a new cache epoch for the slot, so that "Subscriptions" is re-read on the next display (otherwise the host's
/// 3 h listing cache would freeze it).
/// </summary>
public sealed class CreatorFavoritesWatcher : IHostedService
{
    private readonly IUserDataManager _userDataManager;
    private readonly PrivateChannelDirectory _directory;
    private readonly CreatorFolders _creators;
    private readonly ILogger<CreatorFavoritesWatcher> _logger;
    private readonly IChannelFavoritesHost? _favorites;
    private readonly ChannelPlaylists? _playlists;

    /// <summary>
    /// Initializes a new instance of the <see cref="CreatorFavoritesWatcher"/> class.
    /// </summary>
    /// <param name="userDataManager">User data.</param>
    /// <param name="directory">Private channels.</param>
    /// <param name="creators">Channel folders.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="favorites">Host favorites (copies a heart between a channel folder and its playlist; null: no copy).</param>
    /// <param name="playlists">Channel playlists (null: none).</param>
    public CreatorFavoritesWatcher(IUserDataManager userDataManager, PrivateChannelDirectory directory, CreatorFolders creators, ILogger<CreatorFavoritesWatcher> logger, IChannelFavoritesHost? favorites = null, ChannelPlaylists? playlists = null)
    {
        _favorites = favorites;
        _playlists = playlists;
        _userDataManager = userDataManager;
        _directory = directory;
        _creators = creators;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved += OnUserDataSaved;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _userDataManager.UserDataSaved -= OnUserDataSaved;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Handles a user data save.
    /// </summary>
    /// <param name="userId">User.</param>
    /// <param name="item">Item.</param>
    /// <param name="favorite">Saved heart.</param>
    /// <returns>True if the mirror changed.</returns>
    internal bool Handle(Guid userId, BaseItem? item, bool favorite)
    {
        if (item is Playlist && _playlists?.Find(item.Id) is { } playlist)
        {
            // Channel playlist (v0.4.1): its heart is that of its channel.
            return _directory.Slots.IsOwner(playlist.Slot, userId) && playlist.Owner == userId
                && _directory.Slots.Scope(playlist.Slot) is { } playlistScope
                && Record(userId, playlist.Slot, playlistScope, playlist.ClaimId, playlist.FolderExternalId, item.Name, favorite, fromPlaylist: true);
        }

        if (item is not { IsFolder: true } folder
            || !folder.ProviderIds.TryGetValue(OdyseeConstants.ChannelProviderKey, out var channelClaimId)
            || _directory.SlotOfChannel(folder.ChannelId) is not { } slot
            || !_directory.Slots.IsOwner(slot, userId)
            || _directory.Slots.Scope(slot) is not { } scope)
        {
            return false;
        }

        return Record(userId, slot, scope, channelClaimId, folder.ExternalId, folder.Name, favorite, fromPlaylist: false);
    }

    private bool Record(Guid userId, int slot, string scope, string? channelClaimId, string? externalId, string? name, bool favorite, bool fromPlaylist)
    {
        if (!_creators.IsCreatorFolder(scope, channelClaimId, externalId))
        {
            return false;
        }

        if (_favorites is not null)
        {
            // Same heart on the channel folder and on its channel playlist (v0.4.1). The copy saved on the other one
            // comes back here and stops: the first one already carries the value.
            _ = Task.Run(() => MirrorAsync(slot, userId, externalId!, fromPlaylist, favorite));
        }

        if (!_creators.OnFavoriteSaved(slot, scope, channelClaimId, externalId, name, favorite))
        {
            return false;
        }

        _directory.Slots.BumpCacheEpoch(slot);
        _ = Task.Run(() => _creators.FlushAsync(slot, CancellationToken.None));
        _logger.LogDebug("Private Odysee channel {Slot}: channel favorite changed, \"Subscriptions\" to be re-read", slot);
        return true;
    }

    private async Task MirrorAsync(int slot, Guid userId, string externalId, bool fromPlaylist, bool favorite)
    {
        try
        {
            if (await _favorites!.MirrorFavoriteAsync(slot, userId, externalId, fromPlaylist, favorite, CancellationToken.None).ConfigureAwait(false))
            {
                _logger.LogDebug("Private Odysee channel {Slot}: channel favorite copied", slot);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Copying a channel favorite failed ({ErrorType})", ex.GetType().Name);
        }
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        try
        {
            Handle(e.UserId, e.Item, e.UserData?.IsFavorite ?? false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Channel favorites tracking failed ({ErrorType})", ex.GetType().Name);
        }
    }
}
