using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Lists a fixed folder of a private channel as a background task, through the official API (<c>IChannelManager</c>), without
/// a user (the channel guard accepts it: host tasks). The slot's cache epoch is incremented
/// before the listing: the 3 h cache of <c>ChannelManager</c> (L805-850) never masks the refresh.
/// Never called from <c>IChannel.GetChannelItems</c> (global channel lock, ADR-002).
/// </summary>
public sealed class PrivateChannelLister
{
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly PrivateChannelDirectory _directory;
    private readonly IItemIdentityProvider _identity;

    // Resolved on demand: IChannelManager builds the IChannels, which depend (indirectly) on this class.
    private readonly Lazy<IChannelManager> _channelManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="PrivateChannelLister"/> class.
    /// </summary>
    /// <param name="libraryManager">Library.</param>
    /// <param name="userManager">Users.</param>
    /// <param name="services">Service provider (channel manager resolved on demand).</param>
    /// <param name="directory">Private channels.</param>
    /// <param name="identity">Identity.</param>
    public PrivateChannelLister(ILibraryManager libraryManager, IUserManager userManager, IServiceProvider services, PrivateChannelDirectory directory, IItemIdentityProvider identity)
    {
        ArgumentNullException.ThrowIfNull(services);
        _libraryManager = libraryManager;
        _userManager = userManager;
        _directory = directory;
        _identity = identity;
        _channelManager = new Lazy<IChannelManager>(services.GetRequiredService<IChannelManager>, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Gets the channel manager (resolved on demand).</summary>
    public IChannelManager ChannelManager => _channelManager.Value;

    /// <summary>
    /// Jellyfin Id of a fixed folder of an assigned slot.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="folder">Folder.</param>
    /// <returns>The Id, or <see cref="Guid.Empty"/> if the slot is not assigned.</returns>
    public Guid FolderId(int slot, PrivateFolder folder)
        => _directory.Slots.Scope(slot) is { } scope
            ? _directory.FolderId(slot, _identity.GetSlotFolderExternalId(scope, OdyseeChannel.FolderKey(folder)))
            : Guid.Empty;

    /// <summary>
    /// Owner of a slot among the existing users.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The Id, or null.</returns>
    public Guid? FindOwner(int slot)
        => _userManager.GetUsers().Select(u => u.Id).Where(id => _directory.Slots.IsOwner(slot, id)).Cast<Guid?>().FirstOrDefault();

    /// <summary>
    /// Creates the channel entities (without a user: all providers), like the first <c>/Channels</c>.
    /// </summary>
    /// <returns>A task.</returns>
    public Task EnsureChannelEntitiesAsync()
        => ChannelManager.GetChannelsInternalAsync(new ChannelQuery());

    /// <summary>
    /// Lists a fixed folder of an assigned slot (creates the root if needed).
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="folder">Folder.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The Ids of the videos of the folder.</returns>
    public async Task<IReadOnlyList<Guid>> ListFolderAsync(int slot, PrivateFolder folder, CancellationToken cancellationToken)
    {
        var folderId = FolderId(slot, folder);
        if (folderId == Guid.Empty)
        {
            throw new InvalidOperationException("Slot not assigned.");
        }

        var channelId = _directory.ChannelId(slot);
        if (ChannelManager.GetChannel(channelId.ToString("N", CultureInfo.InvariantCulture)) is null)
        {
            await EnsureChannelEntitiesAsync().ConfigureAwait(false);
        }

        var channel = ChannelManager.GetChannel(channelId.ToString("N", CultureInfo.InvariantCulture))
            ?? throw new InvalidOperationException("Private Odysee channel not found.");

        _directory.Slots.BumpCacheEpoch(slot);
        if (_libraryManager.GetItemById(folderId) is not Folder)
        {
            // Root not yet listed: it creates the fixed folders of the current generation.
            await ChannelManager.GetChannelItemsInternal(
                new InternalItemsQuery { ChannelIds = new[] { channel.Id } },
                new Progress<double>(),
                cancellationToken).ConfigureAwait(false);
        }

        if (_libraryManager.GetItemById(folderId) is not Folder target)
        {
            throw new InvalidOperationException("Odysee folder not found after listing the root.");
        }

        var result = await ChannelManager.GetChannelItemsInternal(
            new InternalItemsQuery { ChannelIds = new[] { channel.Id }, ParentId = target.Id },
            new Progress<double>(),
            cancellationToken).ConfigureAwait(false);
        return result.Items.Where(i => !i.IsFolder).Select(i => i.Id).ToArray();
    }
}
