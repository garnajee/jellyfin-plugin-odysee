using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Playlists;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// <see cref="IChannelPlaylistHost"/> on <c>IPlaylistManager</c> (Jellyfin.Controller 12.4.0), like the "Odysee history"
/// playlist (<see cref="HistoryHost"/>): private playlist (<c>Public = false</c>, no share), visible only to its owner
/// (spike v0.2 S6; v0.4.1 spike: bob gets 404 on alice's playlist and finds nothing in his search).
/// </summary>
public sealed class ChannelPlaylistHost : IChannelPlaylistHost
{
    private readonly IPlaylistManager _playlists;
    private readonly ILibraryManager _libraryManager;
    private readonly PrivateChannelDirectory _directory;
    private readonly PrivateChannelLister _lister;
    private readonly OdyseeItemLookup _lookup;
    private readonly IPrivateChannelMaintenanceHost _maintenance;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelPlaylistHost"/> class.
    /// </summary>
    /// <param name="playlists">Playlists.</param>
    /// <param name="libraryManager">Library.</param>
    /// <param name="directory">Private channels.</param>
    /// <param name="lister">Channel listings.</param>
    /// <param name="lookup">Odysee items.</param>
    /// <param name="maintenance">Playlist deletion (own folder only).</param>
    public ChannelPlaylistHost(IPlaylistManager playlists, ILibraryManager libraryManager, PrivateChannelDirectory directory, PrivateChannelLister lister, OdyseeItemLookup lookup, IPrivateChannelMaintenanceHost maintenance)
    {
        _playlists = playlists;
        _libraryManager = libraryManager;
        _directory = directory;
        _lister = lister;
        _lookup = lookup;
        _maintenance = maintenance;
    }

    /// <inheritdoc />
    public async Task<Guid> CreateAsync(Guid owner, string name)
    {
        var result = await _playlists.CreatePlaylist(new PlaylistCreationRequest
        {
            Name = name,
            ItemIdList = Array.Empty<Guid>(),
            MediaType = MediaType.Video,
            UserId = owner,
            Users = Array.Empty<PlaylistUserPermissions>(),
            Public = false,
        }).ConfigureAwait(false);
        return Guid.Parse(result.Id, CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Read like <c>GET /Playlists/{id}/Items</c> does (<c>IPlaylistManager.GetPlaylistForUser</c>), see
    /// <see cref="HistoryHost.GetPlaylistEntries"/>. A link to a deleted video (purged search result) does not count as a
    /// change by the user.
    /// </remarks>
    public ChannelPlaylistState GetState(Guid playlistId, Guid owner, int slot)
    {
        var playlist = _playlists.GetPlaylistForUser(playlistId, owner) as Playlist ?? _libraryManager.GetItemById(playlistId) as Playlist;
        if (playlist is null || playlist.OwnerUserId != owner)
        {
            return ChannelPlaylistState.Missing;
        }

        foreach (var id in playlist.LinkedChildren.Where(c => c.ItemId is not null).Select(c => c.ItemId!.Value))
        {
            if (_libraryManager.GetItemById(id) is null)
            {
                continue;
            }

            if (_lookup.GetOdyseeItem(id) is not { } item || _directory.SlotOfItem(item) != slot)
            {
                return ChannelPlaylistState.Changed;
            }
        }

        return ChannelPlaylistState.Owned;
    }

    /// <inheritdoc />
    public bool Delete(Guid playlistId) => _maintenance.DeletePlaylist(playlistId);

    /// <inheritdoc />
    public Task<IReadOnlyList<Guid>> ListChannelVideosAsync(int slot, string foundFolderExternalId, string folderExternalId, CancellationToken cancellationToken)
        => _lister.ListChannelVideosAsync(slot, foundFolderExternalId, folderExternalId, cancellationToken);

    /// <inheritdoc />
    public async Task AddAsync(Guid playlistId, Guid owner, int slot, IReadOnlyList<Guid> items)
    {
        // Defense in depth (spike S6: AddItemToPlaylistAsync accepts any item): videos of the slot's channel only.
        var own = items.Where(id => _lookup.GetOdyseeItem(id) is { } item && _directory.SlotOfItem(item) == slot).ToList();
        if (own.Count > 0)
        {
            await _playlists.AddItemToPlaylistAsync(playlistId, own, null, owner).ConfigureAwait(false);
        }
    }
}
