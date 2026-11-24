// SPIKE v0.2 (throwaway): admin-only test endpoints. Not production code.
#pragma warning disable CS1591, SA1600, CA1062, CA1822, CA1031, CA1307, CA1305, SA1101, SA1309, SA1611, SA1615, CA1848, CA2254, SA1116, SA1117, SA1118, CA1002, CA1051, SA1401, SA1501
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Playlists;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Odysee.Spike;

[ApiController]
[Route("OdyseeSpike")]
[Authorize(Policy = Policies.RequiresElevation)]
public sealed class SpikeController : ControllerBase
{
    private readonly SpikeSlotStore _store;
    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IPlaylistManager _playlists;

    public SpikeController(SpikeSlotStore store, ILibraryManager library, IUserManager users, IPlaylistManager playlists)
    {
        _store = store;
        _library = library;
        _users = users;
        _playlists = playlists;
    }

    [HttpGet("State")]
    public ActionResult State() => Ok(new
    {
        slots = _store.Snapshot().ToDictionary(kv => kv.Key[..4], kv => kv.Value),
        _store.EnabledCalls,
        _store.ItemCalls,
        _store.Guard,
        _store.CacheKey,
        _store.DynamicAssign,
        _store.Slot3NameOverride,
    });

    [HttpPost("Flags")]
    public ActionResult Flags([FromQuery] bool? guard, [FromQuery] bool? cacheKey, [FromQuery] bool? dynamic, [FromQuery] string? slot3Name, [FromQuery] bool? resetSlot3Name)
    {
        if (guard.HasValue) { _store.Guard = guard.Value; }
        if (cacheKey.HasValue) { _store.CacheKey = cacheKey.Value; }
        if (dynamic.HasValue) { _store.DynamicAssign = dynamic.Value; }
        if (slot3Name is not null) { _store.Slot3NameOverride = slot3Name; }
        if (resetSlot3Name == true) { _store.Slot3NameOverride = null; }
        return State();
    }

    [HttpPost("Assign")]
    public ActionResult Assign([FromQuery] Guid userId, [FromQuery] int slot)
    {
        _store.Set(userId.ToString("N"), slot);
        return State();
    }

    [HttpPost("ClearSlots")]
    public ActionResult ClearSlots()
    {
        _store.Clear();
        return State();
    }

    [HttpPost("Rename")]
    public async Task<ActionResult> Rename([FromQuery] Guid itemId, [FromQuery] string name)
    {
        var item = _library.GetItemById(itemId);
        if (item is null) { return NotFound(); }
        item.Name = name;
        await _library.UpdateItemAsync(item, item.GetParent(), ItemUpdateType.MetadataEdit, CancellationToken.None).ConfigureAwait(false);
        return Ok(new { item.Name, item.SortName });
    }

    [HttpPost("Block")]
    public async Task<ActionResult> Block([FromQuery] Guid userId, [FromQuery] string? channelIds)
    {
        var user = _users.GetUserById(userId);
        if (user is null) { return NotFound(); }
        var ids = (channelIds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).ToArray();
        user.SetPreference(PreferenceKind.BlockedChannels, ids);
        await _users.UpdateUserAsync(user).ConfigureAwait(false);
        return Ok(new { blocked = user.GetPreferenceValues<Guid>(PreferenceKind.BlockedChannels).Length });
    }

    [HttpPost("Playlist/Create")]
    public async Task<ActionResult> PlaylistCreate([FromQuery] Guid userId, [FromQuery] string name, [FromQuery] string ids)
    {
        var result = await _playlists.CreatePlaylist(new PlaylistCreationRequest
        {
            Name = name,
            ItemIdList = ids.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).ToArray(),
            MediaType = MediaType.Video,
            UserId = userId,
            Users = Array.Empty<PlaylistUserPermissions>(),
            Public = false,
        }).ConfigureAwait(false);
        return Ok(new { result.Id });
    }

    [HttpPost("Playlist/Add")]
    public async Task<ActionResult> PlaylistAdd([FromQuery] Guid playlistId, [FromQuery] Guid userId, [FromQuery] string ids, [FromQuery] int? position)
    {
        await _playlists.AddItemToPlaylistAsync(playlistId, ids.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).ToArray(), position, userId).ConfigureAwait(false);
        return Ok();
    }

    [HttpPost("Playlist/Remove")]
    public async Task<ActionResult> PlaylistRemove([FromQuery] string playlistId, [FromQuery] string entryIds)
    {
        await _playlists.RemoveItemFromPlaylistAsync(playlistId, entryIds.Split(',', StringSplitOptions.RemoveEmptyEntries)).ConfigureAwait(false);
        return Ok();
    }

    [HttpPost("Playlist/Move")]
    public async Task<ActionResult> PlaylistMove([FromQuery] string playlistId, [FromQuery] string entryId, [FromQuery] int index, [FromQuery] Guid userId)
    {
        await _playlists.MoveItemAsync(playlistId, entryId, index, userId).ConfigureAwait(false);
        return Ok();
    }

    [HttpGet("Playlist/List")]
    public ActionResult PlaylistList([FromQuery] Guid userId)
        => Ok(_playlists.GetPlaylists(userId).Select(p => new { p.Id, p.Name, p.OpenAccess, shares = p.Shares.Count, owner = p.OwnerUserId == userId, children = p.LinkedChildren.Length }));
}
