using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Playlists;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Creation of the playlists of the plugin under an opaque folder name (v0.4.3). The host names the playlist folder
/// after <c>PlaylistCreationRequest.Name</c> and derives the playlist Id from that path
/// (<c>PlaylistManager.CreatePlaylist</c> L83-130, <c>Folder.AddChild</c> L236, <c>LibraryManager.GetNewItemId</c>,
/// v12.4); item images are served without authentication to whoever knows the Id. The playlist is therefore created
/// under the opaque name (<see cref="Domain.ItemIdentity.ComputePlaylistFolderName"/>), then renamed in place to its
/// displayed name (<see cref="RenameAsync"/>: path and Id unchanged).
/// </summary>
internal static class OpaquePlaylist
{
    /// <summary>
    /// Creates a private video playlist in an opaque folder, then gives it its displayed name. If the rename fails, the
    /// playlist is deleted (never left behind under its folder name) and the error is rethrown.
    /// </summary>
    /// <param name="playlists">Host playlists.</param>
    /// <param name="libraryManager">Library (cached playlist object).</param>
    /// <param name="folderName">Opaque folder name.</param>
    /// <param name="displayName">Displayed name.</param>
    /// <param name="owner">Owner.</param>
    /// <param name="items">Initial items.</param>
    /// <param name="delete">Deletion of a playlist of the plugin (own folder only).</param>
    /// <returns>The playlist Id.</returns>
    public static async Task<Guid> CreateAsync(IPlaylistManager playlists, ILibraryManager libraryManager, string folderName, string displayName, Guid owner, IReadOnlyList<Guid> items, Func<Guid, bool> delete)
    {
        ArgumentNullException.ThrowIfNull(playlists);
        ArgumentNullException.ThrowIfNull(delete);
        if (!Domain.ItemIdentity.IsOpaquePlaylistFolderName(folderName))
        {
            throw new ArgumentException("Not an opaque playlist folder name.", nameof(folderName));
        }

        var result = await playlists.CreatePlaylist(new PlaylistCreationRequest
        {
            Name = folderName,
            ItemIdList = items,
            MediaType = MediaType.Video,
            UserId = owner,
            Users = Array.Empty<PlaylistUserPermissions>(),
            Public = false,
        }).ConfigureAwait(false);
        var id = Guid.Parse(result.Id, CultureInfo.InvariantCulture);
        try
        {
            await RenameAsync(libraryManager, id, owner, displayName).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            delete(id);
            throw;
        }

        return id;
    }

    /// <summary>
    /// Renames a playlist of the owner in place (same folder, same Id) on the library's cached object.
    /// </summary>
    /// <remarks>
    /// Not <c>IPlaylistManager.UpdatePlaylist</c>: it renames the object read by a database query
    /// (<c>GetPlaylistForUser</c>, <c>PlaylistManager.cs</c> L62-65 and L604-638, v12.4), while adding items queues a
    /// metadata refresh with <c>ForceSave</c> on the cached object of <c>GetItemById</c> (L219 and L266-272), which then
    /// saved the former name back (v0.4.3 container validation: the migrated history kept its folder name). Renaming the
    /// cached object and saving it (<c>ILibraryManager.UpdateItemAsync</c>, <c>MetadataEdit</c>: database and
    /// <c>playlist.xml</c>, <c>LibraryManager.UpdateItemsAsync</c> L2660-2668) leaves no stale copy; a metadata refresh
    /// keeps a non-empty name (<c>MetadataService.MergeBaseItemData</c> L1154-1160).
    /// </remarks>
    /// <param name="libraryManager">Library.</param>
    /// <param name="playlistId">Playlist.</param>
    /// <param name="owner">Owner.</param>
    /// <param name="name">New name.</param>
    /// <returns>A task.</returns>
    /// <exception cref="InvalidOperationException">No playlist of this owner.</exception>
    public static Task RenameAsync(ILibraryManager libraryManager, Guid playlistId, Guid owner, string name)
    {
        ArgumentNullException.ThrowIfNull(libraryManager);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (libraryManager.GetItemById(playlistId) is not Playlist playlist || playlist.OwnerUserId != owner)
        {
            throw new InvalidOperationException("Playlist not found.");
        }

        // What BaseItem.UpdateToRepositoryAsync does (BaseItem.cs L1105-1113 and L2418-2419, v12.4), through the injected
        // library manager.
        playlist.Name = name;
        var parent = playlist.ParentId == Guid.Empty ? null : libraryManager.GetItemById(playlist.ParentId);
        return libraryManager.UpdateItemAsync(playlist, parent!, ItemUpdateType.MetadataEdit, CancellationToken.None); // null like GetParent()
    }

    /// <summary>
    /// Indicates whether a playlist lives in a folder named before v0.4.3 (its Id computable from its name).
    /// </summary>
    /// <param name="playlistPath">Path of the playlist (its folder).</param>
    /// <returns>True for a legacy (readable) folder name; false for an opaque one or no path.</returns>
    public static bool IsLegacyPath(string? playlistPath)
        => !string.IsNullOrWhiteSpace(playlistPath)
            && !Domain.ItemIdentity.IsOpaquePlaylistFolderName(Path.GetFileName(Path.TrimEndingDirectorySeparator(playlistPath)));
}
