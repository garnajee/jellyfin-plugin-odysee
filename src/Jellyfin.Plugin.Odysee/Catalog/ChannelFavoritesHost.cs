using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// <see cref="IChannelFavoritesHost"/> on top of the host managers: the heart is read through
/// <c>IUserDataManager.GetUserData(User, BaseItem)</c> (Jellyfin.Controller 12.4.0) on the channel folder, whose
/// Jellyfin Id is the one computed by <see cref="PrivateChannelDirectory.FolderId"/>.
/// </summary>
public sealed class ChannelFavoritesHost : IChannelFavoritesHost
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IUserDataManager _userDataManager;
    private readonly PrivateChannelDirectory _directory;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChannelFavoritesHost"/> class.
    /// </summary>
    /// <param name="libraryManager">Library.</param>
    /// <param name="userManager">Users.</param>
    /// <param name="userDataManager">User data (heart).</param>
    /// <param name="directory">Private channels.</param>
    public ChannelFavoritesHost(ILibraryManager libraryManager, IUserManager userManager, IUserDataManager userDataManager, PrivateChannelDirectory directory)
    {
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

        var item = _libraryManager.GetItemById(_directory.FolderId(slot, folderExternalId));
        if (item is not Folder folder || _directory.SlotOfChannel(folder.ChannelId) != slot
            || !string.Equals(folder.ExternalId, folderExternalId, StringComparison.Ordinal))
        {
            return null;
        }

        return _userDataManager.GetUserData(user, folder)?.IsFavorite ?? false;
    }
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

    /// <summary>
    /// Initializes a new instance of the <see cref="CreatorFavoritesWatcher"/> class.
    /// </summary>
    /// <param name="userDataManager">User data.</param>
    /// <param name="directory">Private channels.</param>
    /// <param name="creators">Channel folders.</param>
    /// <param name="logger">Logger.</param>
    public CreatorFavoritesWatcher(IUserDataManager userDataManager, PrivateChannelDirectory directory, CreatorFolders creators, ILogger<CreatorFavoritesWatcher> logger)
    {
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
        if (item is not { IsFolder: true } folder
            || !folder.ProviderIds.TryGetValue(OdyseeConstants.ChannelProviderKey, out var channelClaimId)
            || _directory.SlotOfChannel(folder.ChannelId) is not { } slot
            || !_directory.Slots.IsOwner(slot, userId)
            || _directory.Slots.Scope(slot) is not { } scope
            || !_creators.OnFavoriteSaved(slot, scope, channelClaimId, folder.ExternalId, folder.Name, favorite))
        {
            return false;
        }

        _directory.Slots.BumpCacheEpoch(slot);
        _ = Task.Run(() => _creators.FlushAsync(slot, CancellationToken.None));
        _logger.LogDebug("Private Odysee channel {Slot}: channel favorite changed, \"Subscriptions\" to be re-read", slot);
        return true;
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
