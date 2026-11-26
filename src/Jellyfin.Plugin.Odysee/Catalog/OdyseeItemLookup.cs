using System;
using System.Linq;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>
/// Determines whether an item belongs to an Odysee channel of the plugin: its <c>ChannelId</c> is one of the private channels
/// (v0.2.0, ADR-002 §9). The shared v0.1.0 channel is no longer part of them (migrated).
/// </summary>
public sealed class OdyseeItemLookup
{
    private static readonly string[] _fixedFolderKeys = Enum.GetValues<PrivateFolder>()
        .Select(OdyseeChannel.FolderKey)
        .Append(ItemIdentity.FoundChannelsFolderKey)
        .ToArray();

    private readonly ILibraryManager _libraryManager;
    private readonly PrivateChannelDirectory _directory;
    private readonly IItemIdentityVerifier? _verifier;

    /// <summary>
    /// Initializes a new instance of the <see cref="OdyseeItemLookup"/> class.
    /// </summary>
    /// <param name="libraryManager">Library.</param>
    /// <param name="directory">Private channels.</param>
    /// <param name="verifier">Verification of external Ids (null: no scope verification, tests).</param>
    public OdyseeItemLookup(ILibraryManager libraryManager, PrivateChannelDirectory directory, IItemIdentityVerifier? verifier = null)
    {
        _libraryManager = libraryManager;
        _directory = directory;
        _verifier = verifier;
    }

    /// <summary>Gets a value indicating whether the external Ids are verified for the current scope.</summary>
    internal bool VerifiesScope => _verifier is not null;

    /// <summary>Gets the private channels.</summary>
    public PrivateChannelDirectory Directory => _directory;

    /// <summary>
    /// Indicates whether a channel Id is that of a private channel of the plugin.
    /// </summary>
    /// <param name="channelId">Channel Id.</param>
    /// <returns>True if it is a channel of the plugin.</returns>
    public bool IsOdyseeChannel(Guid channelId) => _directory.SlotOfChannel(channelId) is not null;

    /// <summary>
    /// Current identity scope of the slot of an item's channel (null: not an item of an assigned channel).
    /// </summary>
    /// <param name="item">Item.</param>
    /// <returns>The scope.</returns>
    public string? ScopeOf(BaseItem? item)
        => item is not null && _directory.SlotOfChannel(item.ChannelId) is { } slot ? _directory.Slots.Scope(slot) : null;

    /// <summary>
    /// Returns the item if it belongs to an Odysee channel of the plugin, otherwise null.
    /// </summary>
    /// <param name="itemId">Identifier.</param>
    /// <returns>The item or null.</returns>
    public BaseItem? GetOdyseeItem(Guid itemId)
    {
        if (itemId.Equals(Guid.Empty))
        {
            return null;
        }

        var item = _libraryManager.GetItemById(itemId);
        return item is not null && IsOdyseeChannel(item.ChannelId) ? item : null;
    }

    /// <summary>
    /// Finds a video item of the Odysee channels by its external Id (dynamic callback, ADR-003 §2). The external Id
    /// depends on the slot: at most one item. Authenticity is verified by the caller.
    /// </summary>
    /// <param name="externalId">External Id.</param>
    /// <returns>The item or null.</returns>
    public BaseItem? FindByExternalId(string externalId)
    {
        var channels = _directory.ChannelIds;
        if (string.IsNullOrEmpty(externalId) || channels.Count == 0)
        {
            return null;
        }

        return _libraryManager.GetItemList(new InternalItemsQuery
        {
            ChannelIds = channels.ToArray(),
            ExternalId = externalId,
            IncludeItemTypes = new[] { BaseItemKind.Video },
            Recursive = true,
            Limit = 2,
        }).FirstOrDefault(i => !i.IsFolder && string.Equals(i.ExternalId, externalId, StringComparison.Ordinal) && IsOdyseeChannel(i.ChannelId));
    }

    /// <summary>
    /// Indicates whether an item (or a channel) belongs to the private channel of another user.
    /// </summary>
    /// <param name="item">Item.</param>
    /// <param name="userId">User of the principal (null: anonymous or API key, always foreign).</param>
    /// <returns>True if the user is not the owner.</returns>
    public bool IsForeign(BaseItem? item, Guid? userId)
    {
        var slot = _directory.SlotOfItem(item);
        return _directory.IsForeign(slot, userId) || (slot is { } s && !IsOfCurrentScope(item!, s));
    }

    /// <summary>
    /// Indicates whether an Id (channel, folder or item) belongs to the private channel of another user. A private
    /// channel Id is recognized without database access.
    /// </summary>
    /// <param name="id">Id.</param>
    /// <param name="userId">User of the principal.</param>
    /// <returns>True if forbidden.</returns>
    public bool IsForeignId(Guid id, Guid? userId)
    {
        if (id == Guid.Empty || _directory.ChannelIds.Count == 0)
        {
            return false;
        }

        if ((_directory.SlotOfChannel(id) ?? _directory.Slots.SlotOfPlaylist(id)) is { } direct)
        {
            return _directory.IsForeign(direct, userId);
        }

        return IsForeign(_libraryManager.GetItemById(id), userId);
    }

    /// <summary>
    /// Indicates whether an item described by its Id and its channel (DTO) belongs to the private channel of another user.
    /// </summary>
    /// <param name="id">Id of the item.</param>
    /// <param name="channelId">Channel of the item.</param>
    /// <param name="userId">User of the principal.</param>
    /// <returns>True if forbidden.</returns>
    public bool IsForeignDto(Guid id, Guid? channelId, Guid? userId)
    {
        var inChannel = channelId is { } c ? _directory.SlotOfChannel(c) : null;
        var slot = inChannel ?? _directory.SlotOfChannel(id) ?? _directory.Slots.SlotOfPlaylist(id);
        if (_directory.IsForeign(slot, userId))
        {
            return true;
        }

        // Item of the owner's channel: verified for the current scope (row of a previous occupant).
        return inChannel is { } s && _verifier is not null && !IsOfCurrentScope(_libraryManager.GetItemById(id), s);
    }

    /// <summary>
    /// Defense in depth (review v0.2, M1 e): an item of a private channel whose external Id does not verify for
    /// the CURRENT scope of the slot (row of a previous occupant left in the database) belongs to nobody.
    /// Videos (claim), channel folders and fixed folders are verified; the channel and the history playlist, outside
    /// the channel, are not.
    /// </summary>
    private bool IsOfCurrentScope(BaseItem? item, int slot)
    {
        // The channel entity itself (Jellyfin gives it its own Id as ChannelId, ChannelManager.cs, v12.4) is
        // not a child of the scope: verifying it as a fixed folder would make it invisible to its owner
        // (regression found in a container, v0.2 validation, D1).
        if (_verifier is null || item is null || item.Id == item.ChannelId || _directory.SlotOfChannel(item.ChannelId) != slot)
        {
            return true;
        }

        if (_directory.Slots.Scope(slot) is not { } scope)
        {
            return false;
        }

        if (!item.IsFolder)
        {
            return item.ProviderIds.TryGetValue(ItemIdentity.ProviderKey, out var claimId) && _verifier.IsAuthentic(item.ExternalId, claimId, scope);
        }

        if (item.ProviderIds.TryGetValue(OdyseeConstants.ChannelProviderKey, out var channelClaimId))
        {
            return _verifier.IsAuthenticChannelFolder(item.ExternalId, channelClaimId, scope);
        }

        return _fixedFolderKeys.Any(key => _verifier.IsAuthenticSlotFolder(item.ExternalId, scope, key));
    }
}
