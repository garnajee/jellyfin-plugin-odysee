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
    private readonly List<MediaBrowser.Model.Playlists.PlaylistCreationRequest> _created = new();
    private readonly List<(Guid Id, string Name)> _renamed = new();
    private readonly List<Guid> _deleted = new();
    private readonly FakeIdentity _identity = new();
    private readonly Guid _createdId = Guid.NewGuid();
    private bool _failRename;

    public ChannelPlaylistHostTests()
    {
        _slots.Store.GetOrAssign(Alice);
        _slots.Store.GetOrAssign(Bob);
        var library = Proxy.Create<ILibraryManager>((m, a) => m.Name switch
        {
            "GetNewItemId" => ItemIdentity.ComputeNewItemId((string)a![0]!, ((Type)a[1]!).FullName!),
            "GetItemById" when a is { Length: 1 } && a[0] is Guid g => _items.GetValueOrDefault(g),
            "UpdateItemAsync" => Rename((Playlist)a![0]!),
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
                case "CreatePlaylist":
                    var request = (MediaBrowser.Model.Playlists.PlaylistCreationRequest)a![0]!;
                    _created.Add(request);
                    _items[_createdId] = new Playlist { Id = _createdId, Name = request.Name, OwnerUserId = request.UserId };
                    return Task.FromResult(new MediaBrowser.Model.Playlists.PlaylistCreationResult(_createdId.ToString("N")));
                case "AddItemToPlaylistAsync":
                    _added.Add(((Guid)a![0]!, (IReadOnlyCollection<Guid>)a[1]!, (Guid)a[3]!));
                    return Task.CompletedTask;
                default:
                    return null;
            }
        });
        var maintenance = Proxy.Create<IPrivateChannelMaintenanceHost>((m, a) =>
        {
            if (m.Name == "DeletePlaylist")
            {
                _deleted.Add((Guid)a![0]!);
                return true;
            }

            return null;
        });
        _host = new ChannelPlaylistHost(playlists, library, directory, null!, new OdyseeItemLookup(library, directory), maintenance, _identity);
    }

    public void Dispose() => _slots.Dispose();

    // The cached object is renamed and saved (OpaquePlaylist.RenameAsync), never a copy read from the database.
    private Task Rename(Playlist playlist)
    {
        _renamed.Add((playlist.Id, playlist.Name));
        return _failRename ? Task.FromException(new InvalidOperationException("save failed")) : Task.CompletedTask;
    }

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

    [Fact]
    public async Task Create_UsesAnOpaqueFolderName_ThenTheChannelNameAsDisplayedName()
    {
        // v0.4.3: the host names the folder (hence the Id) after the creation name; never the channel name any more.
        const string Claim = "0123456789abcdef0123456789abcdef01234567";
        var id = await _host.CreateAsync(Alice, 0, Claim, "linux");

        Assert.Equal(_createdId, id);
        var request = Assert.Single(_created);
        Assert.True(ItemIdentity.IsOpaquePlaylistFolderName(request.Name));
        Assert.DoesNotContain("linux", request.Name, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Claim, request.Name, StringComparison.Ordinal);
        Assert.Equal(Alice, request.UserId);
        Assert.False(request.Public);
        Assert.Empty(request.Users);
        Assert.Equal(new[] { (id, "linux") }, _renamed);
        Assert.Equal("linux", _items[id].Name); // the cached object itself

        await _host.CreateAsync(Bob, 1, Claim, "linux");
        Assert.NotEqual(_created[0].Name, _created[1].Name); // per slot (scope): another user gets another folder
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task Create_FailsClosed_WithoutTheIdentityKey()
    {
        _identity.IsAvailable = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.CreateAsync(Alice, 0, "0123456789abcdef0123456789abcdef01234567", "linux"));

        Assert.Empty(_created); // never a readable folder name as a fallback
    }

    [Fact]
    public async Task Create_DeletesThePlaylist_WhenTheDisplayedNameCannotBeSet()
    {
        _failRename = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.CreateAsync(Alice, 0, "0123456789abcdef0123456789abcdef01234567", "linux"));

        Assert.Equal(new[] { _createdId }, _deleted);
    }
}
