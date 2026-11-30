using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Tests.Playback;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>
/// v0.2.0 step B (ADR-002 §10): channel registry, channel folders, favorites through the Jellyfin core and
/// "Subscriptions".
/// </summary>
public sealed class CreatorFoldersTests : IDisposable
{
    private static readonly Guid Alice = PrivateFixture.Owner;
    private static readonly Guid Bob = PrivateFixture.Other;
    private static readonly string ChanA = new('a', 40);
    private static readonly string ChanB = new('b', 40);
    private readonly TestSlots _slots = new(capacity: 2);
    private readonly ChannelRegistries _registries;
    private readonly FixedTimeProvider _time = new(Claims.Now);
    private readonly RecordingCatalog _api = new();
    private readonly FakeChannelSearch _channelSearch = new();
    private readonly FakeFavorites _favorites = new();
    private readonly FakeSearches _searches = new();

    public CreatorFoldersTests()
    {
        _registries = new ChannelRegistries(_slots.Directory, NullLogger<ChannelRegistry>.Instance);
        _slots.Store.GetOrAssign(Alice);
        _slots.Store.GetOrAssign(Bob);
    }

    private string Scope(int slot) => _slots.Store.Scope(slot)!;

    public void Dispose()
    {
        _registries.Dispose();
        _slots.Dispose();
    }

    private CreatorFolders Creators()
    {
        var cache = new BoundedMemoryCache(timeProvider: _time);
        var thumbs = new ThumbnailUrlCache(cache);
        var folder = new FolderCatalog(_api, new NoText(), cache, new FakeSettings(), thumbs, _time);
        var channels = new ChannelCatalog(_api, _channelSearch, cache, thumbs);
        return new CreatorFolders(_registries, folder, channels, new FakeIdentity(), _favorites, _searches, _time);
    }

    private OdyseeChannel Channel(int slot, CreatorFolders creators)
    {
        var cache = new BoundedMemoryCache(timeProvider: _time);
        var folder = new FolderCatalog(_api, new NoText(), cache, new FakeSettings(), new ThumbnailUrlCache(cache), _time);
        return new OdyseeChannel(slot, folder, null!, _searches, null!, new FakeSettings(), new FakeIdentity(), _slots.Store, NullLogger<OdyseeChannel>.Instance, _time, creators);
    }

    private static OdyseeClaim VideoOf(string id, string channelId, string channelTitle, long release)
    {
        var claim = Claims.Free(id);
        claim.Value!.ReleaseTime = release;
        claim.SigningChannel = new SigningChannel { ClaimId = channelId, Name = "@x", Value = new SigningChannelValue { Title = channelTitle, Thumbnail = new ClaimThumbnail { Url = "https://thumbs.odycdn.com/c.webp" } } };
        return claim;
    }

    private static OdyseeClaim ChannelClaim(string id, string title, params string[] tags) => new()
    {
        ClaimId = id,
        Name = "@chan-" + id[..Math.Min(4, id.Length)],
        ValueType = "channel",
        Value = new ClaimValue { Title = title, Tags = tags.ToList(), Thumbnail = new ClaimThumbnail { Url = "https://thumbs.odycdn.com/c.webp" } },
    };

    // ----- channel guard -----
    [Fact]
    public void ChannelGuard_AcceptsPublicChannels_RefusesMatureUnlistedStreamsAndBadNames()
    {
        Assert.True(ClaimAccessGuard.IsListableChannel(ChannelClaim(ChanA, "Linux")));
        Assert.False(ClaimAccessGuard.IsListableChannel(ChannelClaim(ChanA, "x", "mature")));
        Assert.False(ClaimAccessGuard.IsListableChannel(ChannelClaim(ChanA, "x", "c:unlisted")));
        Assert.False(ClaimAccessGuard.IsListableChannel(ChannelClaim(ChanA, "x", "c:private")));
        Assert.False(ClaimAccessGuard.IsListableChannel(Claims.Free())); // a stream is not a channel
        var noAt = ChannelClaim(ChanA, "x");
        noAt.Name = "linux";
        Assert.False(ClaimAccessGuard.IsListableChannel(noAt));
        var badId = ChannelClaim("8", "x");
        Assert.False(ClaimAccessGuard.IsListableChannel(badId));
        Assert.False(ClaimAccessGuard.IsListableChannel(null));
    }

    // ----- registry -----
    [Fact]
    public async Task Registry_Is0600_SanitizesTitles_AndSurvivesRestart()
    {
        var registry = _registries.For(0);
        Assert.True(registry.Touch(ChanA, "Linux <b>Tips</b> https://piege.invalid/x", _time.Now));
        Assert.False(registry.Touch(ChanA, null, _time.Now)); // empty title: never overwrites
        Assert.False(registry.Touch("not-an-id", "x", _time.Now));
        registry.SetFavorite(ChanA, true);
        await registry.FlushAsync(CancellationToken.None);

        var path = Path.Combine(_slots.Directory, "channels-s00.json");
        Assert.DoesNotContain("piege.invalid", File.ReadAllText(path), StringComparison.Ordinal);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }

        using var reopened = new ChannelRegistries(_slots.Directory, NullLogger<ChannelRegistry>.Instance);
        var known = Assert.Single(reopened.For(0).Channels);
        Assert.Equal(ChanA, known.ClaimId);
        Assert.True(known.IsFavorite);
        Assert.DoesNotContain("<", known.Title, StringComparison.Ordinal);
        Assert.DoesNotContain("piege", known.Title, StringComparison.Ordinal);
        Assert.Empty(reopened.For(1).Channels); // one registry per slot
    }

    [Fact]
    public void Registry_IsBounded_AndNeverEvictsAFavorite()
    {
        var registry = _registries.For(0);
        static string Id(int i) => i.ToString("x40", System.Globalization.CultureInfo.InvariantCulture);
        registry.Touch(Id(0), "oldest favorite", _time.Now.AddDays(-30));
        registry.SetFavorite(Id(0), true);
        for (var i = 1; i <= ChannelRegistry.MaxChannels + 10; i++)
        {
            registry.Touch(Id(i), "c" + i, _time.Now.AddSeconds(i));
        }

        Assert.Equal(ChannelRegistry.MaxChannels, registry.Count);
        Assert.NotNull(registry.Find(Id(0)));
        Assert.Null(registry.Find(Id(1))); // the oldest non-favorite is gone
        Assert.NotNull(registry.Find(Id(ChannelRegistry.MaxChannels + 10)));
    }

    [Fact]
    public void Registry_CorruptFile_IsSetAside()
    {
        Directory.CreateDirectory(_slots.Directory);
        var path = Path.Combine(_slots.Directory, "channels-s01.json");
        File.WriteAllText(path, "{ not json");
        Assert.Equal(0, _registries.For(1).Count);
        Assert.True(File.Exists(path + ".corrupt"));
    }

    // ----- folders -----
    [Fact]
    public async Task ListedVideos_FeedTheChannelsFolder_OfThatSlotOnly_WithoutAnyOdyseeCall()
    {
        var creators = Creators();
        _api.Respond = _ => new[] { VideoOf(new string('1', 40), ChanA, "Channel A", 100), VideoOf(new string('2', 40), ChanB, "Channel B", 200) };
        var channel = Channel(0, creators);
        var root = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice }, CancellationToken.None);
        var trending = root.Items.Single(i => i.Name == OdyseeChannel.FolderName(PrivateFolder.Trending)).Id;
        await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = trending }, CancellationToken.None);
        var calls = _api.Queries.Count;

        var creatorsFolder = root.Items.Single(i => i.Name == OdyseeChannel.FolderName(PrivateFolder.Creators)).Id;
        var listed = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = creatorsFolder }, CancellationToken.None);

        Assert.Equal(calls, _api.Queries.Count); // registry only
        Assert.Equal(2, listed.Items.Count);
        Assert.All(listed.Items, i =>
        {
            Assert.Equal(ChannelItemType.Folder, i.Type);
            Assert.Equal(ChannelFolderType.Container, i.FolderType); // never MusicArtist (spike S5)
            Assert.Matches("^[0-9a-f]{32}$", i.Id);
            Assert.True(string.IsNullOrEmpty(i.ImageUrl));
        });
        Assert.Equal(new[] { "Channel A", "Channel B" }, listed.Items.Select(i => i.Name).Order());
        Assert.Equal(ChanA, listed.Items.Single(i => i.Name == "Channel A").ProviderIds[OdyseeConstants.ChannelProviderKey]);
        Assert.All(listed.Items, i => Assert.False(i.ProviderIds.ContainsKey(OdyseeConstants.ChannelName))); // never mistaken for a video
        Assert.Empty(_registries.For(1).Channels); // Bob does not inherit it
    }

    [Fact]
    public void CreatorFolderIds_AreOpaque_PerSlotAndGeneration()
    {
        var creators = Creators();
        var a0 = creators.CreatorFolderId(Scope(0), ChanA);
        Assert.NotEqual(a0, creators.CreatorFolderId(Scope(1), ChanA));
        Assert.NotEqual(a0, creators.CreatorFolderId(ItemIdentity.SlotScope(0, 2), ChanA));
        Assert.DoesNotContain(ChanA, a0, StringComparison.Ordinal);
        Assert.NotEqual(a0, new FakeIdentity().GetSlotItemExternalId(Scope(0), ChanA)); // domain distinct from the videos
    }

    [Fact]
    public async Task ChannelFolder_ListsItsLatestFreeVideos_ByChannelIds_AndAForgedOrForeignIdListsNothing()
    {
        var creators = Creators();
        _registries.For(0).Touch(ChanA, "Channel A", _time.Now);
        _registries.For(1).Touch(ChanB, "Channel B", _time.Now);
        _api.Respond = q => q.ChannelIds.Count > 0 ? new[] { VideoOf(new string('1', 40), ChanA, "Channel A", 100) } : Array.Empty<OdyseeClaim>();
        var channel = Channel(0, creators);

        var items = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = creators.CreatorFolderId(Scope(0), ChanA) }, CancellationToken.None);
        var query = Assert.Single(_api.Queries);
        Assert.Equal(new[] { ChanA }, query.ChannelIds);
        Assert.Equal(ClaimOrder.Recent, query.Order);
        Assert.True(query.FreeOnly);
        Assert.Single(items.Items);
        Assert.Equal(ChannelItemType.Media, items.Items[0].Type);

        // Bob's channel folder (scope of slot 1) requested in Alice's channel: unknown, empty.
        var foreign = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = creators.CreatorFolderId(Scope(1), ChanB) }, CancellationToken.None);
        Assert.Empty(foreign.Items);
        Assert.Single(_api.Queries);
    }

    // ----- favorites and Subscriptions -----
    [Fact]
    public async Task Subscriptions_ListOneSubFolderPerHeartedChannel_OfTheOwnerOnly_WithoutAnyOdyseeCall()
    {
        var creators = Creators();
        var channel = Channel(0, creators);
        _registries.For(0).Touch(ChanA, "Zeta channel", _time.Now);
        _registries.For(0).Touch(ChanB, "alpha channel", _time.Now);
        _api.Respond = q => q.ChannelIds.Select((c, i) => VideoOf(new string((char)('1' + i), 40), c, "t", 100 + i)).ToArray();
        var folder = SubscriptionsFolder(0);

        // No heart: empty list, no Odysee call.
        Assert.Empty((await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = folder }, CancellationToken.None)).Items);

        _favorites.Hearts[(0, creators.CreatorFolderId(Scope(0), ChanA))] = true;
        _favorites.Hearts[(0, creators.CreatorFolderId(Scope(0), ChanB))] = true;
        var items = (await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = folder }, CancellationToken.None)).Items;
        Assert.Empty(_api.Queries); // listing the sub-folders never calls Odysee
        Assert.Contains((0, Alice), _favorites.Asked); // heart read for the owner
        Assert.Equal(new[] { "alpha channel", "Zeta channel" }, items.Select(i => i.Name)); // sorted by name
        Assert.All(items, i => Assert.Equal(ChannelItemType.Folder, i.Type));
        Assert.Equal(ChanB, items[0].ProviderIds[OdyseeConstants.ChannelProviderKey]); // channel thumbnail, like the Channels folders
        var subA = items[1].Id;
        Assert.Equal(creators.SubscriptionFolderId(Scope(0), ChanA), subA);
        Assert.NotEqual(creators.CreatorFolderId(Scope(0), ChanA), subA); // distinct key from the Channels folder
        Assert.NotEqual(creators.SubscriptionFolderId(Scope(1), ChanA), subA); // per slot scope

        // A sub-folder lists the latest free videos of its channel only.
        var videos = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = subA }, CancellationToken.None);
        Assert.Single(videos.Items);
        Assert.Equal(new[] { ChanA }, _api.Queries.Single().ChannelIds);
        Assert.Equal(OdyseeConstants.FolderItemCount * 2, _api.Queries.Single().PageSize);

        // Heart removed: the sub-folder leaves the list and its Id no longer resolves (empty, never another channel).
        _favorites.Hearts[(0, creators.CreatorFolderId(Scope(0), ChanA))] = false;
        items = (await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = folder }, CancellationToken.None)).Items;
        Assert.Equal(new[] { "alpha channel" }, items.Select(i => i.Name));
        Assert.Empty((await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = subA }, CancellationToken.None)).Items);
        Assert.Empty(_registries.For(1).Favorites);

        // Another slot never resolves Alice's sub-folder.
        Assert.Null(creators.ResolveSubscription(1, Scope(1), creators.SubscriptionFolderId(Scope(0), ChanB)));
    }

    [Fact]
    public void Subscriptions_AreBoundedTo100_AfterSortingByName()
    {
        var creators = Creators();
        var registry = _registries.For(0);
        var ids = Enumerable.Range(1, 120).Select(i => i.ToString("x40", System.Globalization.CultureInfo.InvariantCulture)).ToList();
        foreach (var id in ids)
        {
            registry.Touch(id, "c" + id[^3..], _time.Now);
            _favorites.Hearts[(0, creators.CreatorFolderId(Scope(0), id))] = true;
        }

        var folders = creators.ListSubscriptions(0, Scope(0), Alice);
        Assert.Equal(CreatorFolders.MaxSubscriptionFolders, folders.Count);
        Assert.Equal(100, folders.Count);
        Assert.Equal(folders.Select(f => f.Name).Order(StringComparer.OrdinalIgnoreCase), folders.Select(f => f.Name));
        Assert.Empty(_api.Queries);
    }

    [Fact]
    public void Verifier_AcceptsTheSubscriptionSubFolder_ForTheCurrentScopeOnly()
    {
        var real = new ItemIdentityProvider(new FakeKeyStore(), new FakeCensus(), new FakeConfigurationAccessor(), new Jellyfin.Plugin.Odysee.Diagnostics.RecentErrors(), NullLogger<ItemIdentityProvider>.Instance);
        string Sub(int slot, string channel) => real.GetSlotFolderExternalId(Scope(slot), ItemIdentity.SubscriptionFolderKey(channel));
        Assert.True(real.IsAuthenticChannelFolder(Sub(0, ChanA), ChanA, Scope(0)));
        Assert.True(real.IsAuthenticChannelFolder(real.GetSlotFolderExternalId(Scope(0), ItemIdentity.CreatorFolderKey(ChanA)), ChanA, Scope(0)));
        Assert.False(real.IsAuthenticChannelFolder(Sub(0, ChanA), ChanA, Scope(1))); // previous or other scope
        Assert.False(real.IsAuthenticChannelFolder(Sub(0, ChanA), ChanB, Scope(0))); // forged claim_id
        Assert.NotEqual(Sub(0, ChanA), real.GetSlotFolderExternalId(Scope(0), ItemIdentity.CreatorFolderKey(ChanA)));
    }

    [Fact]
    public async Task Subscriptions_HostTaskWithoutUser_UsesTheOwner_OrThrowsRatherThanAnEmptyList()
    {
        var creators = Creators();
        var channel = Channel(0, creators);
        _favorites.Owner = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.GetChannelItems(new InternalChannelItemQuery { FolderId = SubscriptionsFolder(0) }, CancellationToken.None));
        _favorites.Owner = Alice;
        Assert.Empty((await channel.GetChannelItems(new InternalChannelItemQuery { FolderId = SubscriptionsFolder(0) }, CancellationToken.None)).Items);
    }

    [Fact]
    public void FavoritesHost_ReadsTheHeartThroughIUserDataManager_ForTheOwnersFolderOnly()
    {
        var creators = Creators();
        var externalId = creators.CreatorFolderId(Scope(0), ChanA);
        var folderId = _slots.ChannelDirectory.FolderId(0, externalId);
        var folder = new Folder { Id = folderId, ChannelId = _slots.ChannelDirectory.ChannelId(0), ExternalId = externalId };
        var alice = new User("alice", "default", "default") { Id = Alice };
        var bob = new User("bob", "default", "default") { Id = Bob };
        var asked = new List<(Guid User, Guid Item)>();
        var library = Proxy.Create<ILibraryManager>((m, a) => m.Name == "GetItemById" && a![0] is Guid g && g == folderId ? folder : null);
        var users = Proxy.Create<IUserManager>((m, a) => m.Name switch
        {
            "GetUserById" => (Guid)a![0]! == Alice ? alice : (Guid)a[0]! == Bob ? bob : null,
            "GetUsers" => new[] { alice, bob },
            _ => null,
        });
        var userData = Proxy.Create<IUserDataManager>((m, a) =>
        {
            if (m.Name == "GetUserData")
            {
                asked.Add((((User)a![0]!).Id, ((BaseItem)a[1]!).Id));
                return new UserItemData { Key = externalId, IsFavorite = ((User)a[0]!).Id == Alice };
            }

            return null;
        });
        var host = new ChannelFavoritesHost(library, users, userData, _slots.ChannelDirectory);

        Assert.Equal(Alice, host.OwnerOf(0));
        Assert.Equal(Bob, host.OwnerOf(1));
        Assert.True(host.IsFavorite(0, Alice, externalId));
        Assert.Null(host.IsFavorite(0, Bob, externalId));   // not the owner of slot 0
        Assert.Null(host.IsFavorite(1, Bob, externalId));   // the folder does not belong to the channel of slot 1
        Assert.Null(host.IsFavorite(0, Alice, creators.CreatorFolderId(Scope(0), ChanB))); // absent from the database
        Assert.Equal(new[] { (Alice, folderId) }, asked);
    }

    [Fact]
    public void Watcher_ReflectsTheOwnersHeart_BumpsTheCacheEpoch_AndIgnoresOthers()
    {
        var creators = Creators();
        var externalId = creators.CreatorFolderId(Scope(0), ChanA);
        var watcher = new CreatorFavoritesWatcher(Proxy.Create<IUserDataManager>((_, _) => null), _slots.ChannelDirectory, creators, NullLogger<CreatorFavoritesWatcher>.Instance);
        var folder = new Folder
        {
            Id = Guid.NewGuid(),
            ChannelId = _slots.ChannelDirectory.ChannelId(0),
            ExternalId = externalId,
            Name = "Channel A",
            ProviderIds = new Dictionary<string, string> { [OdyseeConstants.ChannelProviderKey] = ChanA },
        };
        var epoch = _slots.Store.CacheEpoch(0);

        Assert.False(watcher.Handle(Bob, folder, true));       // not the owner
        var forged = new Folder { Id = Guid.NewGuid(), ChannelId = folder.ChannelId, ExternalId = new string('0', 32), ProviderIds = folder.ProviderIds };
        Assert.False(watcher.Handle(Alice, forged, true));     // inauthentic external Id
        Assert.Equal(epoch, _slots.Store.CacheEpoch(0));

        Assert.True(watcher.Handle(Alice, folder, true));
        Assert.Equal(new[] { ChanA }, _registries.For(0).Favorites);
        Assert.Equal("Channel A", _registries.For(0).Find(ChanA)!.Title);
        Assert.True(_slots.Store.CacheEpoch(0) > epoch);
        Assert.False(watcher.Handle(Alice, folder, true));     // unchanged
        Assert.True(watcher.Handle(Alice, folder, false));
        Assert.Empty(_registries.For(0).Favorites);
    }

    private ChannelPlaylists Playlists() => new(_slots.Store, new Lazy<IChannelPlaylistHost>(() => new OwnedPlaylists()), null, NullLogger<ChannelPlaylists>.Instance, _time);

    [Fact]
    public async Task Watcher_AHeartOnAChannelPlaylist_IsTheHeartOfItsChannel_ForItsOwnerOnly()
    {
        var creators = Creators();
        var externalId = creators.CreatorFolderId(Scope(0), ChanA);
        using var playlists = Playlists();
        var id = (await playlists.EnsureAsync(0, Alice, creators.FoundFolderId(Scope(0)), new[] { new ChannelPlaylistRequest(ChanA, "Channel A", externalId) }, CancellationToken.None))[0];
        var watcher = new CreatorFavoritesWatcher(Proxy.Create<IUserDataManager>((_, _) => null), _slots.ChannelDirectory, creators, NullLogger<CreatorFavoritesWatcher>.Instance, null, playlists);
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = id, Name = "Channel A", OwnerUserId = Alice };
        var epoch = _slots.Store.CacheEpoch(0);

        Assert.False(watcher.Handle(Bob, playlist, true));                                                   // not the owner
        Assert.False(watcher.Handle(Alice, new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid() }, true)); // not a channel playlist
        Assert.Equal(epoch, _slots.Store.CacheEpoch(0));

        Assert.True(watcher.Handle(Alice, playlist, true));
        Assert.Equal(new[] { ChanA }, _registries.For(0).Favorites);                                         // feeds "Subscriptions"
        Assert.True(_slots.Store.CacheEpoch(0) > epoch);
        Assert.True(watcher.Handle(Alice, playlist, false));
        Assert.Empty(_registries.For(0).Favorites);
    }

    [Fact]
    public async Task FavoritesHost_ReadsTheChannelPlaylistHeartToo_AndCopiesHeartsBothWays()
    {
        var creators = Creators();
        var externalId = creators.CreatorFolderId(Scope(0), ChanA);
        using var playlists = Playlists();
        var playlistId = (await playlists.EnsureAsync(0, Alice, creators.FoundFolderId(Scope(0)), new[] { new ChannelPlaylistRequest(ChanA, "Channel A", externalId) }, CancellationToken.None))[0];
        var folderId = _slots.ChannelDirectory.FolderId(0, externalId);
        var folder = new Folder { Id = folderId, ChannelId = _slots.ChannelDirectory.ChannelId(0), ExternalId = externalId };
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = playlistId, OwnerUserId = Alice };
        var alice = new User("alice", "default", "default") { Id = Alice };
        var folderPresent = false;
        var hearts = new Dictionary<Guid, UserItemData>
        {
            [folderId] = new UserItemData { Key = "f", IsFavorite = false },
            [playlistId] = new UserItemData { Key = "p", IsFavorite = true },
        };
        var saved = new List<(Guid Item, bool Favorite)>();
        var library = Proxy.Create<ILibraryManager>((m, a) => m.Name == "GetItemById" && a![0] is Guid g ? (g == playlistId ? playlist : g == folderId && folderPresent ? folder : null) : null);
        var users = Proxy.Create<IUserManager>((m, a) => m.Name == "GetUserById" && (Guid)a![0]! == Alice ? alice : null);
        var userData = Proxy.Create<IUserDataManager>((m, a) =>
        {
            switch (m.Name)
            {
                case "GetUserData":
                    return hearts[((BaseItem)a![1]!).Id];
                case "SaveUserData" when a![2] is UserItemData data:
                    saved.Add((((BaseItem)a[1]!).Id, data.IsFavorite));
                    return null;
                default:
                    return null;
            }
        });
        var host = new ChannelFavoritesHost(library, users, userData, _slots.ChannelDirectory, null, playlists);

        Assert.True(host.IsFavorite(0, Alice, externalId));     // channel folder not created yet: the playlist's heart
        folderPresent = true;
        Assert.True(host.IsFavorite(0, Alice, externalId));     // either one is enough
        Assert.Null(host.IsFavorite(0, Bob, externalId));

        Assert.True(await host.MirrorFavoriteAsync(0, Alice, externalId, fromPlaylist: true, favorite: true, CancellationToken.None));
        Assert.Equal(new[] { (folderId, true) }, saved);        // the folder keeps the heart once the playlist is gone
        Assert.False(await host.MirrorFavoriteAsync(0, Alice, externalId, fromPlaylist: true, favorite: true, CancellationToken.None)); // unchanged: stops

        hearts[folderId].IsFavorite = false;                    // the user removes the heart in "Channels"
        Assert.True(await host.MirrorFavoriteAsync(0, Alice, externalId, fromPlaylist: false, favorite: false, CancellationToken.None));
        Assert.Equal((playlistId, false), saved[^1]);           // removed in "Channels": removed on the playlist too
        Assert.False(host.IsFavorite(0, Alice, externalId));
        Assert.False(await host.MirrorFavoriteAsync(0, Bob, externalId, fromPlaylist: false, favorite: true, CancellationToken.None));
    }

    [Fact]
    public async Task SearchFolder_StartsWithFoundChannels_WhichListsTheLiveSearchChannels()
    {
        var creators = Creators();
        var channel = Channel(0, creators);
        _searches.Channels[0] = new[] { new ChannelCandidate(ChanA, "Linux <i>Chan</i>") };
        var search = SearchFolder(0);

        var listed = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = search }, CancellationToken.None);
        var found = listed.Items[0];
        Assert.Equal("Found channels", found.Name);
        Assert.Equal(ChannelItemType.Folder, found.Type);

        var channels = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = found.Id }, CancellationToken.None);
        var item = Assert.Single(channels.Items);
        Assert.Equal("Linux Chan", item.Name);
        Assert.Equal(creators.CreatorFolderId(Scope(0), ChanA), item.Id);

        // The folder of the found channel can be listed even before it enters the registry.
        _api.Respond = _ => Array.Empty<OdyseeClaim>();
        Assert.Empty((await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = item.Id }, CancellationToken.None)).Items);
        Assert.Single(_api.Queries);
    }

    [Fact]
    public async Task ChannelSearch_HydratesAndGuardsEachChannel_RemembersTheThumbnail_AndNeverKeysTheCacheOnTheTerm()
    {
        var cache = new BoundedMemoryCache(timeProvider: _time);
        var thumbs = new ThumbnailUrlCache(cache);
        var catalog = new ChannelCatalog(_api, _channelSearch, cache, thumbs);
        _channelSearch.Ids = new[] { ChanA, ChanB, "bad" };
        _api.Respond = _ => new[] { ChannelClaim(ChanA, "Linux"), ChannelClaim(ChanB, "Adult", "mature") };

        var found = await catalog.SearchAsync("secret-term", "fingerprint", CancellationToken.None);

        var only = Assert.Single(found);
        Assert.Equal(ChanA, only.ClaimId);
        Assert.Equal(ClaimOrder.AsRequested, _api.Queries.Single().Order);
        Assert.True(thumbs.TryGet(ChanA, out _));
        Assert.False(thumbs.TryGet(ChanB, out _));
        Assert.True(cache.TryGet("odysee:channel-search:10:fingerprint", out IReadOnlyList<ChannelCandidate>? cached));
        Assert.NotNull(cached);
        await catalog.SearchAsync("secret-term", "fingerprint", CancellationToken.None);
        Assert.Equal(1, _channelSearch.Calls);
    }

    private string SubscriptionsFolder(int slot) => new FakeIdentity().GetSlotFolderExternalId(Scope(slot), OdyseeChannel.FolderKey(PrivateFolder.Subscriptions));

    private string SearchFolder(int slot) => new FakeIdentity().GetSlotFolderExternalId(Scope(slot), OdyseeChannel.FolderKey(PrivateFolder.Search));

    internal sealed class RecordingCatalog : IOdyseeCatalogApi
    {
        public List<ClaimQuery> Queries { get; } = new();

        public Func<ClaimQuery, IReadOnlyList<OdyseeClaim>> Respond { get; set; } = _ => Array.Empty<OdyseeClaim>();

        public Task<IReadOnlyList<OdyseeClaim>> SearchClaimsAsync(ClaimQuery query, CancellationToken cancellationToken)
        {
            Queries.Add(query);
            return Task.FromResult(Respond(query));
        }

        public Task<OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken) => Task.FromResult<OdyseeClaim?>(null);
    }

    internal sealed class FakeChannelSearch : IOdyseeChannelSearchApi
    {
        public int Calls { get; private set; }

        public IReadOnlyList<string> Ids { get; set; } = Array.Empty<string>();

        public Task<IReadOnlyList<string>> SearchChannelsAsync(string term, int from, int size, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Ids);
        }
    }

    private sealed class FakeFavorites : IChannelFavoritesHost
    {
        public Guid? Owner { get; set; } = Alice;

        public Dictionary<(int Slot, string Folder), bool> Hearts { get; } = new();

        public HashSet<(int Slot, Guid Owner)> Asked { get; } = new();

        public Guid? OwnerOf(int slot) => slot == 0 ? Owner : Bob;

        public bool? IsFavorite(int slot, Guid owner, string folderExternalId)
        {
            Asked.Add((slot, owner));
            return Hearts.TryGetValue((slot, folderExternalId), out var heart) ? heart : null;
        }

        public Task<bool> MirrorFavoriteAsync(int slot, Guid owner, string folderExternalId, bool fromPlaylist, bool favorite, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class OwnedPlaylists : IChannelPlaylistHost
    {
        public Task<Guid> CreateAsync(Guid owner, int slot, string claimId, string name) => Task.FromResult(Guid.NewGuid());

        public ChannelPlaylistState GetState(Guid playlistId, Guid owner, int slot) => ChannelPlaylistState.Owned;

        public bool Delete(Guid playlistId) => true;

        public Task<IReadOnlyList<Guid>> ListChannelVideosAsync(int slot, string foundFolderExternalId, string folderExternalId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<Guid>>(Array.Empty<Guid>());

        public Task AddAsync(Guid playlistId, Guid owner, int slot, IReadOnlyList<Guid> items) => Task.CompletedTask;
    }

    private sealed class FakeSearches : ISearchClaimSource
    {
        public Dictionary<int, IReadOnlyList<ChannelCandidate>> Channels { get; } = new();

        public IReadOnlyList<CatalogEntry> ClaimsForSlot(int slot) => Array.Empty<CatalogEntry>();

        public IReadOnlyList<ChannelCandidate> ChannelsForSlot(int slot) => Channels.GetValueOrDefault(slot, Array.Empty<ChannelCandidate>());

        public void ForgetSlot(int slot)
        {
        }
    }

    private sealed class NoText : IOdyseeTextSearchApi
    {
        public Task<IReadOnlyList<string>> SearchAsync(string term, int from, int size, CancellationToken cancellationToken)
            => throw new InvalidOperationException("no lighthouse call expected");
    }
}
