using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.Odysee.Domain;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.Odysee.Catalog;

/// <summary>Fixed folders at the root of a private channel (logical key: part of their external Id, never change it).</summary>
public enum PrivateFolder
{
    /// <summary>Subscriptions (favorite channels, step B).</summary>
    Subscriptions = 0,

    /// <summary>Channels encountered (step B).</summary>
    Creators,

    /// <summary>Trending.</summary>
    Trending,

    /// <summary>Recent.</summary>
    Recent,

    /// <summary>Results of the user's recent searches.</summary>
    Search,

    /// <summary>Watched videos moved out of their original list (retention, ADR-002 §3).</summary>
    Kept,
}

/// <summary>
/// Mapping between slots, private channels and Jellyfin Ids (ADR-002 §9). Channel Id:
/// <c>GetNewItemId("Channel " + name, typeof(Channel))</c> (<c>ChannelManager.cs</c> L604-609); item Id:
/// <c>GetNewItemId(externalId + name + "16", type)</c> (L941-951), computed by <see cref="ILibraryManager"/> to
/// respect <c>EnableCaseSensitiveItemIds</c>. Does not depend on item identity (the identity key
/// census depends on it).
/// </summary>
public sealed class PrivateChannelDirectory
{
    private readonly UserSlotStore _slots;
    private readonly ILibraryManager _libraryManager;
    private readonly object _lock = new();
    private Guid[]? _channelIds;
    private Dictionary<Guid, int>? _slotByChannel;
    private Guid? _legacyChannelId;

    /// <summary>
    /// Initializes a new instance of the <see cref="PrivateChannelDirectory"/> class.
    /// </summary>
    /// <param name="slots">Slots.</param>
    /// <param name="libraryManager">Library (Id formula).</param>
    public PrivateChannelDirectory(UserSlotStore slots, ILibraryManager libraryManager)
    {
        _slots = slots;
        _libraryManager = libraryManager;
    }

    /// <summary>Gets the slot store.</summary>
    public UserSlotStore Slots => _slots;

    /// <summary>Gets the Id of the shared v0.1.0 channel ("Odysee"), to be migrated.</summary>
    public Guid LegacyChannelId => _legacyChannelId ??= _libraryManager.GetNewItemId("Channel " + ItemIdentity.ChannelName, typeof(Channel));

    /// <summary>
    /// Gets the Ids of all registered private channels. Slot key unreadable: Ids derived from the provider names
    /// recorded in <c>slots.json</c> (CLOSED failure: their items stay recognized, hence forbidden to
    /// everyone); empty only if neither the key nor the recorded names are available.
    /// </summary>
    public IReadOnlyList<Guid> ChannelIds => Ensure() ? _channelIds! : Array.Empty<Guid>();

    /// <summary>
    /// Id of the channel of a slot.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <returns>The Id.</returns>
    public Guid ChannelId(int slot) => Ensure() ? _channelIds![slot] : Guid.Empty;

    /// <summary>
    /// Slot of a private channel.
    /// </summary>
    /// <param name="channelId">Id of a channel.</param>
    /// <returns>The slot, or null if it is not a private channel of the plugin.</returns>
    public int? SlotOfChannel(Guid channelId)
        => channelId != Guid.Empty && Ensure() && _slotByChannel!.TryGetValue(channelId, out var slot) ? slot : null;

    /// <summary>
    /// Slot of an item: that of its channel (or its own if it is the channel).
    /// </summary>
    /// <param name="item">Item.</param>
    /// <returns>The slot, or null.</returns>
    public int? SlotOfItem(BaseItem? item)
        => item is null ? null : SlotOfChannel(item.ChannelId) ?? SlotOfChannel(item.Id) ?? _slots.SlotOfPlaylist(item.Id);

    /// <summary>
    /// Jellyfin Id of a video of a slot.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="externalId">External Id.</param>
    /// <returns>The Id.</returns>
    public Guid VideoId(int slot, string externalId)
        => _libraryManager.GetNewItemId(externalId + _slots.ProviderName(slot) + ItemIdentity.ChannelIdSuffix, typeof(Video));

    /// <summary>
    /// Jellyfin Id of a folder of a slot.
    /// </summary>
    /// <param name="slot">Slot.</param>
    /// <param name="externalId">External Id of the folder.</param>
    /// <returns>The Id.</returns>
    public Guid FolderId(int slot, string externalId)
        => _libraryManager.GetNewItemId(externalId + _slots.ProviderName(slot) + ItemIdentity.ChannelIdSuffix, typeof(Folder));

    /// <summary>
    /// Indicates whether an item (or channel) of a private channel is forbidden to a user: it belongs to a private channel
    /// whose owner is not the user (no user: API key or anonymous, always forbidden; unreadable slot key:
    /// forbidden to everyone).
    /// </summary>
    /// <param name="slot">Slot of the item (null: not a private item).</param>
    /// <param name="userId">User of the principal, or null.</param>
    /// <returns>True if forbidden.</returns>
    public bool IsForeign(int? slot, Guid? userId)
        => slot is { } s && (userId is not { } uid || !_slots.IsAvailable || !_slots.IsOwner(s, uid));

    private bool Ensure()
    {
        if (_channelIds is not null)
        {
            return true;
        }

        lock (_lock)
        {
            // Unreadable key: ProviderName returns the recorded names, identical to those of the key (they are derived from it).
            if (_channelIds is null && (_slots.IsAvailable || _slots.HasStoredProviderNames))
            {
                var ids = Enumerable.Range(0, ItemIdentity.MaxSlots)
                    .Select(s => _libraryManager.GetNewItemId("Channel " + _slots.ProviderName(s), typeof(Channel)))
                    .ToArray();
                var bySlot = new Dictionary<Guid, int>();
                for (var s = 0; s < ids.Length; s++)
                {
                    bySlot.TryAdd(ids[s], s);
                }

                _slotByChannel = bySlot;
                _channelIds = ids;
            }

            return _channelIds is not null;
        }
    }
}
