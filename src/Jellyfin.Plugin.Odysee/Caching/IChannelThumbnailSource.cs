using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Odysee.Caching;

/// <summary>
/// Square channel thumbnail (v0.4.2), served from the disk cache: shared between the catalog (channel playlists) and the
/// image layer that fills the cache (<c>Images.ChannelThumbnailSource</c>). Validated image bytes only, never a URL.
/// </summary>
public interface IChannelThumbnailSource
{
    /// <summary>
    /// Returns the channel's square thumbnail, or null (URL unknown, refused, or fetch failed).
    /// </summary>
    /// <param name="claimId">Channel claim_id.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The image, or null.</returns>
    Task<DiskCacheEntry?> GetAsync(string claimId, CancellationToken cancellationToken);
}
