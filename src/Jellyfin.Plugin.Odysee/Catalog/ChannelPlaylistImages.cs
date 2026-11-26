using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// <see cref="IChannelPlaylistImages"/> on the host's image API, the way <c>ImageController.SetItemImage</c> stores an
/// uploaded image (Jellyfin.Api v12.4 L379-380): <c>IProviderManager.SaveImage(item, stream, mime, Primary)</c> then
/// <c>UpdateToRepositoryAsync(ImageUpdate)</c>. A playlist saves its images locally (<c>Playlist.IsSaveLocalMetadataEnabled</c>
/// is true and its path is a folder, <c>ImageSaver.SaveImage</c> L89-133 v12.4), so the file lands in the playlist's own
/// folder (<c>folder.*</c> or <c>poster.*</c>) and is deleted with it (<see cref="PrivateChannelMaintenanceHost.IsOwnPlaylistFolder"/>).
/// Outside the internal metadata folder, it is never replaced by the host's playlist collage
/// (<c>BaseDynamicImageProvider.FetchAsync</c>), so the channel thumbnail stays after the playlist is filled. Only bytes
/// validated by the safe image fetcher (<see cref="IChannelThumbnailSource"/>) are handed over: no URL in any field of the item.
/// </summary>
public sealed class ChannelPlaylistImages : IChannelPlaylistImages
{
    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly IChannelThumbnailSource _thumbnails;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelPlaylistImages"/> class.
    /// </summary>
    /// <param name="libraryManager">Library.</param>
    /// <param name="providerManager">Host image storage.</param>
    /// <param name="thumbnails">Channel thumbnails (resizer, cache).</param>
    public ChannelPlaylistImages(ILibraryManager libraryManager, IProviderManager providerManager, IChannelThumbnailSource thumbnails)
    {
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _thumbnails = thumbnails;
    }

    /// <inheritdoc />
    public async Task<bool> EnsureImageAsync(Guid playlistId, string claimId, CancellationToken cancellationToken)
    {
        if (_libraryManager.GetItemById(playlistId) is not Playlist playlist || playlist.HasImage(ImageType.Primary, 0))
        {
            return false;
        }

        var image = await _thumbnails.GetAsync(claimId, cancellationToken).ConfigureAwait(false);
        if (image is null || _libraryManager.GetItemById(playlistId) is not Playlist current || current.HasImage(ImageType.Primary, 0))
        {
            return false;
        }

        // Local write, never cancelled half-way (a partial file would be left in the playlist folder).
        var stream = new MemoryStream(image.Content.ToArray(), writable: false);
        await using (stream.ConfigureAwait(false))
        {
            await _providerManager.SaveImage(current, stream, image.ContentType, ImageType.Primary, null, CancellationToken.None).ConfigureAwait(false);
        }

        await current.UpdateToRepositoryAsync(ItemUpdateType.ImageUpdate, CancellationToken.None).ConfigureAwait(false);
        return true;
    }
}
