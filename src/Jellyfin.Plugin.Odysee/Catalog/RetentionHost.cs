using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>Presence of an item in the database.</summary>
/// <param name="Exists">The item exists.</param>
/// <param name="ParentId">Parent of the item (empty if it has none).</param>
public readonly record struct ItemPresence(bool Exists, Guid ParentId);

/// <summary>Owner's activity on an item (read, never written).</summary>
/// <param name="Resumable">Playback in progress.</param>
/// <param name="PlayedRecently">Watched recently.</param>
/// <param name="Favorite">Jellyfin favorite.</param>
public readonly record struct ItemActivity(bool Resumable, bool PlayedRecently, bool Favorite)
{
    /// <summary>Gets a value indicating whether the item must be kept.</summary>
    public bool Keep => Resumable || PlayedRecently || Favorite;
}

/// <summary>
/// Host operations required for per-slot retention, all through the official APIs (never direct
/// database writes): presence, owner's activity, listing of the "Kept" folder of the private channel.
/// </summary>
public interface IRetentionHost
{
    /// <summary>Jellyfin Id of a video of a slot for an external Id.</summary>
    /// <param name="slot">Slot.</param>
    /// <param name="externalId">External Id.</param>
    /// <returns>The Id.</returns>
    Guid GetVideoId(int slot, string externalId);

    /// <summary>Jellyfin Id of the "Kept" folder of an assigned slot (empty otherwise).</summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The Id.</returns>
    Guid GetKeptFolderId(int slot);

    /// <summary>Presence of an item in the database.</summary>
    /// <param name="itemId">Jellyfin Id.</param>
    /// <returns>The presence.</returns>
    ItemPresence GetPresence(Guid itemId);

    /// <summary>Activity of the slot owner on an item (read, never written).</summary>
    /// <param name="itemId">Jellyfin Id.</param>
    /// <param name="ownerId">Owner.</param>
    /// <param name="playedSince">"Watched" entries older than this are ignored.</param>
    /// <returns>The activity, or null if the item or the user is absent.</returns>
    ItemActivity? GetActivity(Guid itemId, Guid ownerId, DateTimeOffset playedSince);

    /// <summary>Owner of a slot among the existing users.</summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The Id, or null.</returns>
    Guid? FindOwner(int slot);

    /// <summary>Lists the "Kept" folder of a slot (creates the missing items, purges the others).</summary>
    /// <param name="slot">Slot.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The number of videos listed.</returns>
    Task<int> RefreshKeptAsync(int slot, CancellationToken cancellationToken);
}

/// <summary>Implementation on <see cref="ILibraryManager"/>, <see cref="PrivateChannelLister"/> and user data.</summary>
public sealed class RetentionHost : IRetentionHost
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly PrivateChannelDirectory _directory;
    private readonly PrivateChannelLister _lister;
    private readonly ILogger<RetentionHost> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionHost"/> class.
    /// </summary>
    /// <param name="libraryManager">Library.</param>
    /// <param name="userManager">Users.</param>
    /// <param name="userDataManager">User data.</param>
    /// <param name="directory">Private channels.</param>
    /// <param name="lister">Listing of the private channel folders.</param>
    /// <param name="logger">Logger.</param>
    public RetentionHost(
        ILibraryManager libraryManager,
        IUserManager userManager,
        IUserDataManager userDataManager,
        PrivateChannelDirectory directory,
        PrivateChannelLister lister,
        ILogger<RetentionHost> logger)
    {
        _libraryManager = libraryManager;
        _userManager = userManager;
        _userDataManager = userDataManager;
        _directory = directory;
        _lister = lister;
        _logger = logger;
    }

    /// <inheritdoc />
    public Guid GetVideoId(int slot, string externalId) => _directory.VideoId(slot, externalId);

    /// <inheritdoc />
    public Guid GetKeptFolderId(int slot) => _lister.FolderId(slot, PrivateFolder.Kept);

    /// <inheritdoc />
    public ItemPresence GetPresence(Guid itemId)
        => _libraryManager.GetItemById(itemId) is { } item ? new ItemPresence(true, item.ParentId) : new ItemPresence(false, Guid.Empty);

    /// <inheritdoc />
    public ItemActivity? GetActivity(Guid itemId, Guid ownerId, DateTimeOffset playedSince)
    {
        if (_libraryManager.GetItemById(itemId) is not { } item || _userManager.GetUserById(ownerId) is not { } user)
        {
            return null;
        }

        var data = _userDataManager.GetUserData(user, item);
        if (data is null)
        {
            return new ItemActivity(false, false, false);
        }

        var resumable = data.PlaybackPositionTicks > 0 && !data.Played;
        var played = data.Played && (data.LastPlayedDate is null || new DateTimeOffset(data.LastPlayedDate.Value, TimeSpan.Zero) >= playedSince);
        return new ItemActivity(resumable, played, data.IsFavorite);
    }

    /// <inheritdoc />
    public Guid? FindOwner(int slot) => _lister.FindOwner(slot);

    /// <inheritdoc />
    public async Task<int> RefreshKeptAsync(int slot, CancellationToken cancellationToken)
    {
        var ids = await _lister.ListFolderAsync(slot, PrivateFolder.Kept, cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("Kept folder of slot {Slot} refreshed: {Count} items", slot, ids.Count);
        return ids.Count;
    }
}
