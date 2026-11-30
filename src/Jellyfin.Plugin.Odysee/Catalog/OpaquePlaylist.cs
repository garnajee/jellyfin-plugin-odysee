using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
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
/// displayed name with <c>IPlaylistManager.UpdatePlaylist</c> (Name only: path and Id unchanged, L604-638).
/// </summary>
internal static class OpaquePlaylist
{
    /// <summary>
    /// Creates a private video playlist in an opaque folder, then gives it its displayed name. If the rename fails, the
    /// playlist is deleted (never left behind under its folder name) and the error is rethrown.
    /// </summary>
    /// <param name="playlists">Host playlists.</param>
    /// <param name="folderName">Opaque folder name.</param>
    /// <param name="displayName">Displayed name.</param>
    /// <param name="owner">Owner.</param>
    /// <param name="items">Initial items.</param>
    /// <param name="delete">Deletion of a playlist of the plugin (own folder only).</param>
    /// <returns>The playlist Id.</returns>
    public static async Task<Guid> CreateAsync(IPlaylistManager playlists, string folderName, string displayName, Guid owner, IReadOnlyList<Guid> items, Func<Guid, bool> delete)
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
            await playlists.UpdatePlaylist(new PlaylistUpdateRequest { Id = id, UserId = owner, Name = displayName }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            delete(id);
            throw;
        }

        return id;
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
