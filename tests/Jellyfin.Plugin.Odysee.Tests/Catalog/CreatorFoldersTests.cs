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
/// v0.2.0 étape B (ADR-002 §10) : registre des chaînes, dossiers de chaînes, favoris par le cœur Jellyfin et
/// « Abonnements ».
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

    // ----- garde des chaînes -----
    [Fact]
    public void ChannelGuard_AcceptsPublicChannels_RefusesMatureUnlistedStreamsAndBadNames()
    {
        Assert.True(ClaimAccessGuard.IsListableChannel(ChannelClaim(ChanA, "Linux")));
        Assert.False(ClaimAccessGuard.IsListableChannel(ChannelClaim(ChanA, "x", "mature")));
        Assert.False(ClaimAccessGuard.IsListableChannel(ChannelClaim(ChanA, "x", "c:unlisted")));
        Assert.False(ClaimAccessGuard.IsListableChannel(ChannelClaim(ChanA, "x", "c:private")));
        Assert.False(ClaimAccessGuard.IsListableChannel(Claims.Free())); // un flux n'est pas une chaîne
        var noAt = ChannelClaim(ChanA, "x");
        noAt.Name = "linux";
        Assert.False(ClaimAccessGuard.IsListableChannel(noAt));
        var badId = ChannelClaim("8", "x");
        Assert.False(ClaimAccessGuard.IsListableChannel(badId));
        Assert.False(ClaimAccessGuard.IsListableChannel(null));
    }

    // ----- registre -----
    [Fact]
    public async Task Registry_Is0600_SanitizesTitles_AndSurvivesRestart()
    {
        var registry = _registries.For(0);
        Assert.True(registry.Touch(ChanA, "Linux <b>Tips</b> https://piege.invalid/x", _time.Now));
        Assert.False(registry.Touch(ChanA, null, _time.Now)); // titre vide : jamais d'écrasement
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
        Assert.Empty(reopened.For(1).Channels); // un registre par emplacement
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
        Assert.Null(registry.Find(Id(1))); // la plus ancienne non favorite est partie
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

    // ----- dossiers -----
    [Fact]
    public async Task ListedVideos_FeedTheChannelsFolder_OfThatSlotOnly_WithoutAnyOdyseeCall()
    {
        var creators = Creators();
        _api.Respond = _ => new[] { VideoOf(new string('1', 40), ChanA, "Chaîne A", 100), VideoOf(new string('2', 40), ChanB, "Chaîne B", 200) };
        var channel = Channel(0, creators);
        var root = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice }, CancellationToken.None);
        var trending = root.Items.Single(i => i.Name == OdyseeChannel.FolderName(PrivateFolder.Trending)).Id;
        await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = trending }, CancellationToken.None);
        var calls = _api.Queries.Count;

        var creatorsFolder = root.Items.Single(i => i.Name == OdyseeChannel.FolderName(PrivateFolder.Creators)).Id;
        var listed = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = creatorsFolder }, CancellationToken.None);

        Assert.Equal(calls, _api.Queries.Count); // registre seul
        Assert.Equal(2, listed.Items.Count);
        Assert.All(listed.Items, i =>
        {
            Assert.Equal(ChannelItemType.Folder, i.Type);
            Assert.Equal(ChannelFolderType.Container, i.FolderType); // jamais MusicArtist (spike S5)
            Assert.Matches("^[0-9a-f]{32}$", i.Id);
            Assert.True(string.IsNullOrEmpty(i.ImageUrl));
        });
        Assert.Equal(new[] { "Chaîne A", "Chaîne B" }, listed.Items.Select(i => i.Name).Order());
        Assert.Equal(ChanA, listed.Items.Single(i => i.Name == "Chaîne A").ProviderIds[OdyseeConstants.ChannelProviderKey]);
        Assert.All(listed.Items, i => Assert.False(i.ProviderIds.ContainsKey(OdyseeConstants.ChannelName))); // jamais pris pour une vidéo
        Assert.Empty(_registries.For(1).Channels); // Bob n'en hérite pas
    }

    [Fact]
    public void CreatorFolderIds_AreOpaque_PerSlotAndGeneration()
    {
        var creators = Creators();
        var a0 = creators.CreatorFolderId(Scope(0), ChanA);
        Assert.NotEqual(a0, creators.CreatorFolderId(Scope(1), ChanA));
        Assert.NotEqual(a0, creators.CreatorFolderId(ItemIdentity.SlotScope(0, 2), ChanA));
        Assert.DoesNotContain(ChanA, a0, StringComparison.Ordinal);
        Assert.NotEqual(a0, new FakeIdentity().GetSlotItemExternalId(Scope(0), ChanA)); // domaine distinct des vidéos
    }

    [Fact]
    public async Task ChannelFolder_ListsItsLatestFreeVideos_ByChannelIds_AndAForgedOrForeignIdListsNothing()
    {
        var creators = Creators();
        _registries.For(0).Touch(ChanA, "Chaîne A", _time.Now);
        _registries.For(1).Touch(ChanB, "Chaîne B", _time.Now);
        _api.Respond = q => q.ChannelIds.Count > 0 ? new[] { VideoOf(new string('1', 40), ChanA, "Chaîne A", 100) } : Array.Empty<OdyseeClaim>();
        var channel = Channel(0, creators);

        var items = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = creators.CreatorFolderId(Scope(0), ChanA) }, CancellationToken.None);
        var query = Assert.Single(_api.Queries);
        Assert.Equal(new[] { ChanA }, query.ChannelIds);
        Assert.Equal(ClaimOrder.Recent, query.Order);
        Assert.True(query.FreeOnly);
        Assert.Single(items.Items);
        Assert.Equal(ChannelItemType.Media, items.Items[0].Type);

        // Dossier de chaîne de Bob (portée de l'emplacement 1) demandé dans le canal d'Alice : inconnu, vide.
        var foreign = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = creators.CreatorFolderId(Scope(1), ChanB) }, CancellationToken.None);
        Assert.Empty(foreign.Items);
        Assert.Single(_api.Queries);
    }

    // ----- favoris et Abonnements -----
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
        Assert.Null(host.IsFavorite(0, Bob, externalId));   // pas le propriétaire de l'emplacement 0
        Assert.Null(host.IsFavorite(1, Bob, externalId));   // le dossier n'appartient pas au canal de l'emplacement 1
        Assert.Null(host.IsFavorite(0, Alice, creators.CreatorFolderId(Scope(0), ChanB))); // absent de la base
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
            Name = "Chaîne A",
            ProviderIds = new Dictionary<string, string> { [OdyseeConstants.ChannelProviderKey] = ChanA },
        };
        var epoch = _slots.Store.CacheEpoch(0);

        Assert.False(watcher.Handle(Bob, folder, true));       // pas le propriétaire
        var forged = new Folder { Id = Guid.NewGuid(), ChannelId = folder.ChannelId, ExternalId = new string('0', 32), ProviderIds = folder.ProviderIds };
        Assert.False(watcher.Handle(Alice, forged, true));     // Id externe non authentique
        Assert.Equal(epoch, _slots.Store.CacheEpoch(0));

        Assert.True(watcher.Handle(Alice, folder, true));
        Assert.Equal(new[] { ChanA }, _registries.For(0).Favorites);
        Assert.Equal("Chaîne A", _registries.For(0).Find(ChanA)!.Title);
        Assert.True(_slots.Store.CacheEpoch(0) > epoch);
        Assert.False(watcher.Handle(Alice, folder, true));     // inchangé
        Assert.True(watcher.Handle(Alice, folder, false));
        Assert.Empty(_registries.For(0).Favorites);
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

        // Le dossier de la chaîne trouvée se liste même avant son entrée au registre.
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
            => throw new InvalidOperationException("aucun appel lighthouse attendu");
    }
}
