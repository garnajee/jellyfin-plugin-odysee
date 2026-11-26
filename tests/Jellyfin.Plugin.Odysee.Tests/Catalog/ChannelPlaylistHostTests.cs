using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Tests.Playback;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>
/// v0.4.1: state of a channel playlist (the only guard against deleting a playlist the user changed) and the videos it
/// may receive.
/// </summary>
public sealed class ChannelPlaylistHostTests : IDisposable
{
    private static readonly Guid Alice = PrivateFixture.Owner;
    private static readonly Guid Bob = PrivateFixture.Other;
    private readonly TestSlots _slots = new(capacity: 2);
    private readonly Dictionary<Guid, BaseItem> _items = new();
    private readonly List<(Guid Playlist, IReadOnlyCollection<Guid> Items, Guid User)> _added = new();
    private readonly ChannelPlaylistHost _host;
    private readonly Guid _aliceVideo = Guid.NewGuid();
    private readonly Guid _bobVideo = Guid.NewGuid();
    private readonly Guid _libraryMovie = Guid.NewGuid();

    public ChannelPlaylistHostTests()
    {
        _slots.Store.GetOrAssign(Alice);
        _slots.Store.GetOrAssign(Bob);
        var library = Proxy.Create<ILibraryManager>((m, a) => m.Name switch
        {
            "GetNewItemId" => ItemIdentity.ComputeNewItemId((string)a![0]!, ((Type)a[1]!).FullName!),
            "GetItemById" when a is { Length: 1 } && a[0] is Guid g => _items.GetValueOrDefault(g),
            _ => null,
        });
        var directory = _slots.DirectoryOver(library);
        _items[_aliceVideo] = new Video { Id = _aliceVideo, ChannelId = directory.ChannelId(0) };
        _items[_bobVideo] = new Video { Id = _bobVideo, ChannelId = directory.ChannelId(1) };
        _items[_libraryMovie] = new Video { Id = _libraryMovie };
        var playlists = Proxy.Create<IPlaylistManager>((m, a) =>
        {
            switch (m.Name)
            {
                case "GetPlaylistForUser":
                    return null; // the cached object of GetItemById is read instead
                case "AddItemToPlaylistAsync":
                    _added.Add(((Guid)a![0]!, (IReadOnlyCollection<Guid>)a[1]!, (Guid)a[3]!));
                    return Task.CompletedTask;
                default:
                    return null;
            }
        });
        _host = new ChannelPlaylistHost(playlists, library, directory, null!, new OdyseeItemLookup(library, directory), Proxy.Create<IPrivateChannelMaintenanceHost>((_, _) => null));
    }

    public void Dispose() => _slots.Dispose();

    private Guid Playlist(Guid owner, params Guid[] entries)
    {
        var id = Guid.NewGuid();
        _items[id] = new Playlist { Id = id, OwnerUserId = owner, LinkedChildren = entries.Select(e => new LinkedChild { ItemId = e }).ToArray() };
        return id;
    }

    [Fact]
    public void State_OnlyVideosOfTheSlot_OrDeletedVideos_IsStillThePlugins()
    {
        Assert.Equal(ChannelPlaylistState.Owned, _host.GetState(Playlist(Alice), Alice, 0));
        Assert.Equal(ChannelPlaylistState.Owned, _host.GetState(Playlist(Alice, _aliceVideo, Guid.NewGuid()), Alice, 0)); // purged video
    }

    [Fact]
    public void State_AnyOtherItem_HandsThePlaylistOverToTheUser()
    {
        Assert.Equal(ChannelPlaylistState.Changed, _host.GetState(Playlist(Alice, _aliceVideo, _libraryMovie), Alice, 0));
        Assert.Equal(ChannelPlaylistState.Changed, _host.GetState(Playlist(Alice, _bobVideo), Alice, 0));
    }

    [Fact]
    public void State_DeletedOrAnotherOwner_IsMissing()
    {
        Assert.Equal(ChannelPlaylistState.Missing, _host.GetState(Guid.NewGuid(), Alice, 0));
        Assert.Equal(ChannelPlaylistState.Missing, _host.GetState(Playlist(Bob), Alice, 0));
    }

    [Fact]
    public async Task Add_KeepsOnlyTheVideosOfTheSlot()
    {
        var playlist = Playlist(Alice);

        await _host.AddAsync(playlist, Alice, 0, new[] { _aliceVideo, _bobVideo, _libraryMovie, Guid.NewGuid() });
        await _host.AddAsync(playlist, Alice, 0, new[] { _bobVideo });

        var call = Assert.Single(_added);
        Assert.Equal(playlist, call.Playlist);
        Assert.Equal(new[] { _aliceVideo }, call.Items);
        Assert.Equal(Alice, call.User);
    }
}
