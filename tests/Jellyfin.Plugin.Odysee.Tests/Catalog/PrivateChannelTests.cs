using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>ADR-002 §9: slots, generations, opaque names, channel guard, per-user isolated Ids.</summary>
public sealed class PrivateChannelTests : IDisposable
{
    private static readonly Guid Alice = PrivateFixture.Owner;
    private static readonly Guid Bob = PrivateFixture.Other;
    private readonly TestSlots _slots = new(capacity: 2);

    public void Dispose() => _slots.Dispose();

    [Fact]
    public void Channel_IsUnrated()
    {
        // A4 revoked (v0.3.0): GeneralAudience maps to a null OfficialRating (ChannelManager.cs L523-532, v12.4).
        Assert.Equal(ChannelParentalRating.GeneralAudience, Channel(0).ParentalRating);
    }

    // ----- assignment and generation -----
    [Fact]
    public void FirstRequest_AssignsTheFirstFreeSlot_Once_AndPersistsIt()
    {
        Assert.Equal(0, _slots.Store.GetOrAssign(Alice));
        Assert.Equal(0, _slots.Store.GetOrAssign(Alice));
        Assert.Equal(1, _slots.Store.GetOrAssign(Bob));
        Assert.Null(_slots.Store.GetOrAssign(Guid.NewGuid())); // capacity 2: pool full, no channel
        Assert.Null(_slots.Store.GetOrAssign(Guid.Empty));

        var reopened = _slots.Open(); // restart: never a redistribution
        Assert.Equal(0, reopened.FindSlot(Alice));
        Assert.Equal(1, reopened.FindSlot(Bob));
        Assert.Equal(_slots.Store.Generation(0), reopened.Generation(0)); // persisted generation
        Assert.True(reopened.Generation(0) > 0);
    }

    [Fact]
    public void Store_IsA0600File_WithoutAnyUserIdInClear()
    {
        _slots.Store.GetOrAssign(Alice);
        var path = Path.Combine(_slots.Directory, "slots.json");
        var json = File.ReadAllText(path);
        Assert.DoesNotContain(Alice.ToString("N"), json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Alice.ToString("D"), json, StringComparison.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }

    [Fact]
    public void ReleasedSlot_IsNeverReassignedBeforeThePurge_AndTheNextOwnerGetsANewGeneration()
    {
        _slots.Store.GetOrAssign(Alice);
        var aliceScope = _slots.Store.Scope(0);
        _slots.Store.GetOrAssign(Bob);

        Assert.Equal(0, _slots.Store.Release(Alice));
        Assert.Null(_slots.Store.Scope(0));
        Assert.Null(_slots.Store.FindSlot(Alice));
        var carol = Guid.NewGuid();
        Assert.Null(_slots.Store.GetOrAssign(carol)); // slot 0 being purged, 1 occupied

        var aliceGeneration = _slots.Store.Generation(0);
        _slots.Store.CompletePurge(0);
        Assert.Equal(0, _slots.Store.GetOrAssign(carol));
        Assert.NotEqual(aliceGeneration, _slots.Store.Generation(0)); // drawn at random, never Alice's
        Assert.NotEqual(aliceScope, _slots.Store.Scope(0));

        // Same claim, same slot: different external Ids for the former and the new occupant.
        var key = TestKeys.Sequential();
        Assert.NotEqual(
            ItemIdentity.ComputeSlotItemExternalId(key, aliceScope!, Claims.FreeId),
            ItemIdentity.ComputeSlotItemExternalId(key, _slots.Store.Scope(0)!, Claims.FreeId));
    }

    [Fact]
    public void ReleaseMissing_ReleasesSlotsOfDeletedUsers_Only()
    {
        _slots.Store.GetOrAssign(Alice);
        _slots.Store.GetOrAssign(Bob);
        Assert.Equal(new[] { 1 }, _slots.Store.ReleaseMissing(() => new[] { Alice }).Released);
        Assert.Equal(SlotState.Purging, _slots.Store.Snapshot()[1].State);
        Assert.Equal(0, _slots.Store.FindSlot(Alice));
    }

    [Fact]
    public void ReleaseMissing_ReleasesNothing_WhenTheUserListIsEmptyOrAMassDepartureLooksSuspicious()
    {
        using var slots = new TestSlots(capacity: 12);
        var users = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var user in users)
        {
            slots.Store.GetOrAssign(user);
        }

        var empty = slots.Store.ReleaseMissing(() => Array.Empty<Guid>()); // host not ready
        Assert.Empty(empty.Released);
        Assert.Equal(0, empty.Withheld);

        var mass = slots.Store.ReleaseMissing(() => users.Take(3).ToArray()); // 3 > max(2, 25 % de 6)
        Assert.Empty(mass.Released);
        Assert.Equal(3, mass.Withheld);
        Assert.Equal(6, slots.Store.Snapshot().Count(s => s.State == SlotState.Assigned));

        var few = slots.Store.ReleaseMissing(() => users.Take(4).ToArray());
        Assert.Equal(2, few.Released.Count);
        Assert.Equal(0, few.Withheld);
    }

    [Fact]
    public void CorruptStore_IsSetAside_AndEverySlotIsPurgedWithAFreshGeneration_NeverRedistributed()
    {
        _slots.Store.GetOrAssign(Alice);
        File.WriteAllText(Path.Combine(_slots.Directory, "slots.json"), "{not json");

        var reopened = _slots.Open();
        Assert.Null(reopened.GetOrAssign(Bob)); // everything is being purged
        Assert.True(reopened.Snapshot().All(s => s.State == SlotState.Purging));
        Assert.True(reopened.Generation(0) > 1);
        Assert.True(File.Exists(Path.Combine(_slots.Directory, "slots.json.corrupt")));
    }

    [Fact]
    public void LostSlotKey_WithAnExistingStore_ResetsEverySlot()
    {
        _slots.Store.GetOrAssign(Alice);
        _slots.Keys.FileExists = false; // key recreated: the fingerprints no longer match

        var reopened = _slots.Open();
        Assert.Null(reopened.FindSlot(Alice));
        Assert.True(reopened.Snapshot().All(s => s.State == SlotState.Purging));
    }

    [Fact]
    public void MissingStore_WithAnExistingKey_ResetsEverySlot_SoTheNextOwnerNeverReusesTheFirstGeneration()
    {
        Assert.Equal(0, _slots.Store.GetOrAssign(Alice));
        var aliceScope = _slots.Store.Scope(0);
        File.Delete(Path.Combine(_slots.Directory, "slots.json"));

        var reopened = _slots.Open();
        Assert.Null(reopened.GetOrAssign(Bob)); // everything is being purged before reassignment
        reopened.CompletePurge(0);
        Assert.Equal(0, reopened.GetOrAssign(Bob));
        Assert.NotEqual(1, reopened.Generation(0));
        Assert.NotEqual(aliceScope, reopened.Scope(0));
    }

    [Fact]
    public void FreshInstall_WritesAnEmptyStore_SoARestartBeforeAnyAssignmentIsNotAMissingStore()
    {
        // TestSlots simulates a first installation (key created on open).
        Assert.True(File.Exists(Path.Combine(_slots.Directory, "slots.json")));
        var reopened = _slots.Open();
        Assert.Equal(0, reopened.GetOrAssign(Alice));
        Assert.True(reopened.Generation(0) > 0);
    }

    [Fact]
    public void CorruptSlotKey_KeepsTheStoredProviderNames_SoTheHostNeverWipesTheChannels()
    {
        var name = _slots.Store.ProviderName(3);
        _slots.Keys.NextStatus = KeyLoadStatus.Corrupt;
        var reopened = _slots.Open();
        Assert.False(reopened.IsAvailable);
        Assert.Equal(name, reopened.ProviderName(3));
        Assert.Null(reopened.GetOrAssign(Alice)); // channels disabled, no assignment
    }

    [Fact]
    public void Capacity_IsBoundedBetween2And32()
    {
        _slots.Capacity = 1;
        Assert.Equal(2, _slots.Store.Capacity);
        _slots.Capacity = 99;
        Assert.Equal(ItemIdentity.MaxSlots, _slots.Store.Capacity);
    }

    // ----- opaque names (trap S1) -----
    [Fact]
    public void ProviderNames_AreOpaque_Unique_StableAndNeverTheDisplayName()
    {
        var names = Enumerable.Range(0, ItemIdentity.MaxSlots).Select(_slots.Store.ProviderName).ToList();
        Assert.Equal(ItemIdentity.MaxSlots, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(names, n =>
        {
            Assert.Matches("^odysee-[0-9a-f]{20}$", n);
            Assert.False(string.Equals(n, ItemIdentity.ChannelName, StringComparison.OrdinalIgnoreCase));
        });
        Assert.Equal(names, Enumerable.Range(0, ItemIdentity.MaxSlots).Select(_slots.Open().ProviderName));

        // Depends on the key: not computable without it.
        var other = new byte[32];
        Assert.NotEqual(names[0], ItemIdentity.ComputeProviderName(other, 0));
    }

    [Fact]
    public void Formulas_AreFrozen_ForAFixedTestKey()
    {
        var key = TestKeys.Sequential();
        Assert.Equal(ItemIdentity.ComputeProviderName(key, 0), ItemIdentity.ComputeProviderName(TestKeys.Sequential(), 0));
        Assert.Equal("s00g1", ItemIdentity.SlotScope(0, 1));
        Assert.Equal("s31g12", ItemIdentity.SlotScope(31, 12));
        Assert.Matches("^[0-9a-f]{32}$", ItemIdentity.ComputeSlotItemExternalId(key, "s00g1", Claims.FreeId));
        Assert.NotEqual(
            ItemIdentity.ComputeSlotItemExternalId(key, "s00g1", Claims.FreeId),
            ItemIdentity.ComputeSlotFolderExternalId(key, "s00g1", Claims.FreeId)); // separate domains
        Assert.NotEqual(
            ItemIdentity.ComputeSlotItemExternalId(key, "s00g1", Claims.FreeId),
            ItemIdentity.ComputeItemExternalId(key, Claims.FreeId)); // distinct from the v0.1.0 formula
    }

    [Fact]
    public void Registrator_RegistersOneChannelPerSlot()
    {
        var services = new ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, null!);
        Assert.Equal(ItemIdentity.MaxSlots, services.Count(d => d.ServiceType == typeof(IChannel)));
    }

    // ----- channel: visibility, guard, cache, Id -----
    private OdyseeChannel Channel(int slot, FakeIdentity? identity = null, SlotAssignment? assignment = null, FakeSettings? settings = null)
    {
        var time = new FixedTimeProvider(Claims.Now);
        var cache = new Jellyfin.Plugin.Odysee.Caching.BoundedMemoryCache(timeProvider: time);
        var catalog = new FolderCatalog(new NoCatalog(), new NoText(), cache, new FakeSettings(), new Jellyfin.Plugin.Odysee.Caching.ThumbnailUrlCache(cache), time);
        return new OdyseeChannel(slot, catalog, null!, new NoSearches(), null!, settings ?? new FakeSettings(), identity ?? new FakeIdentity(), _slots.Store, NullLogger<OdyseeChannel>.Instance, time, assignment: assignment);
    }

    [Fact]
    public async Task RootFolders_FollowTheLanguage_WithTheSameIds_AndANewDataVersion()
    {
        _slots.Store.GetOrAssign(Alice);
        var settings = new FakeSettings();
        var channel = Channel(0, settings: settings);
        var english = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice }, CancellationToken.None);
        var englishVersion = channel.DataVersion;
        Assert.Equal(new[] { "Subscriptions", "Channels", "Trending", "Recent", "Search", "Kept" }, english.Items.Select(i => i.Name));
        Assert.StartsWith("Free Odysee videos", channel.Description, StringComparison.Ordinal);

        settings.Language = "fr";
        var french = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice }, CancellationToken.None);
        Assert.Equal(new[] { "Abonnements", "Chaînes", "Tendances", "Récents", "Recherche", "Conservées" }, french.Items.Select(i => i.Name));
        Assert.Equal(english.Items.Select(i => i.Id), french.Items.Select(i => i.Id)); // Ids never depend on the language
        Assert.NotEqual(englishVersion, channel.DataVersion); // new listing cache: the host renames the container folders
    }

    [Fact]
    public async Task LanguageRoundTrip_GivesANewDataVersion_EachTime_SoTheFoldersAreRenamedBothWays()
    {
        // D2 (v0.3.0 container validation): en -> fr -> en within 3 h used to hit the host's still fresh "8-en" listing
        // file, so the folders stayed French. The language epoch makes every switch a new cache key.
        _slots.Store.GetOrAssign(Alice);
        var settings = new FakeSettings();
        var channel = Channel(0, settings: settings);
        var versions = new List<string>();
        var names = new List<string>();
        foreach (var language in new[] { "en", "fr", "en" })
        {
            if (!string.Equals(settings.Language, language, StringComparison.Ordinal))
            {
                settings.Language = language;
                settings.LanguageEpoch++;
            }

            var root = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice }, CancellationToken.None);
            versions.Add(channel.DataVersion);
            names.Add(root.Items[0].Name);
        }

        Assert.Equal(new[] { "Subscriptions", "Abonnements", "Subscriptions" }, names);
        Assert.Equal(3, versions.Distinct(StringComparer.Ordinal).Count()); // the third differs from the first
        Assert.Equal("9-en-0-0", versions[0]);
        Assert.Equal("9-en-2-0", versions[2]);
    }

    [Theory]
    [InlineData(false, true, new[] { "Subscriptions", "Channels", "Recent", "Search", "Kept" })]
    [InlineData(true, false, new[] { "Subscriptions", "Channels", "Trending", "Search", "Kept" })]
    [InlineData(false, false, new[] { "Subscriptions", "Channels", "Search", "Kept" })]
    public async Task HiddenTrendingOrRecent_IsNotListedAtTheRoot_AndTheOtherIdsAreUnchanged(bool trending, bool recent, string[] expected)
    {
        _slots.Store.GetOrAssign(Alice);
        var settings = new FakeSettings();
        var channel = Channel(0, settings: settings);
        var all = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice }, CancellationToken.None);

        settings.ShowTrending = trending;
        settings.ShowRecent = recent;
        var root = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice }, CancellationToken.None);

        Assert.Equal(expected, root.Items.Select(i => i.Name));
        Assert.Equal(expected.Length, root.TotalRecordCount);
        foreach (var item in root.Items)
        {
            Assert.Equal(all.Items.Single(i => i.Name == item.Name).Id, item.Id); // never a new Id
        }
    }

    [Theory]
    [InlineData("trending")]
    [InlineData("recent")]
    public async Task HiddenFolder_MakesNoOdyseeCall_AndListsNothing(string key)
    {
        // NoCatalog throws on any Odysee call: a stale copy of the hidden folder must not reach the catalog.
        _slots.Store.GetOrAssign(Alice);
        var identity = new FakeIdentity();
        var settings = new FakeSettings { ShowTrending = false, ShowRecent = false };
        var channel = Channel(0, identity: identity, settings: settings);
        var folderId = identity.GetSlotFolderExternalId(_slots.Store.Scope(0)!, key);

        var result = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice, FolderId = folderId }, CancellationToken.None);

        Assert.Empty(result.Items);
        Assert.Equal(0, result.TotalRecordCount);
    }

    [Fact]
    public async Task ShownAgain_TheFolderComesBackWithTheSameId_AndEveryChangeGivesANewDataVersion()
    {
        _slots.Store.GetOrAssign(Alice);
        var settings = new FakeSettings();
        var channel = Channel(0, settings: settings);
        var before = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice }, CancellationToken.None);
        var versions = new List<string> { channel.DataVersion };

        settings.ShowTrending = false;
        settings.FolderEpoch++; // done by Plugin.KeepPluginManagedFields when the setting changes
        versions.Add(channel.DataVersion);
        settings.ShowTrending = true;
        settings.FolderEpoch++;
        versions.Add(channel.DataVersion);
        var after = await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice }, CancellationToken.None);

        Assert.Equal(before.Items.Select(i => i.Id), after.Items.Select(i => i.Id));
        Assert.Equal(3, versions.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal("9-en-0-2", versions[2]);
    }

    [Fact]
    public void IsEnabledFor_IsTrueOnlyForTheSlotOwner_AndNeverThrows()
    {
        var http = new Microsoft.AspNetCore.Http.HttpContextAccessor();
        var users = Jellyfin.Plugin.Odysee.Tests.Playback.Proxy.Create<MediaBrowser.Controller.Library.IUserManager>((method, args) =>
        {
            if (method.Name != "GetUserById" || args?[0] is not Guid id)
            {
                return null;
            }

            var user = new Jellyfin.Database.Implementations.Entities.User("u", "default", "default") { Id = id };
            Jellyfin.Data.UserEntityExtensions.SetPermission(user, Jellyfin.Database.Implementations.Enums.PermissionKind.EnableAllChannels, true);
            return user;
        });
        var assignment = new SlotAssignment(_slots.ChannelDirectory, http, new Lazy<MediaBrowser.Controller.Library.IUserManager>(() => users));
        void As(Guid user) => http.HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
        {
            User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
                new[] { new System.Security.Claims.Claim(OdyseeConstants.UserIdClaimType, user.ToString("N")) }, "Test")),
        };

        var first = Channel(0, assignment: assignment);
        var second = Channel(1, assignment: assignment);
        Assert.False(first.IsEnabledFor(Alice.ToString("N")));  // outside Alice's request: never an assignment
        As(Alice);
        Assert.True(first.IsEnabledFor(Alice.ToString("N")));  // assignment on her first request
        Assert.False(second.IsEnabledFor(Alice.ToString("N")));
        Assert.False(first.IsEnabledFor(Bob.ToString("N")));    // Bob gets slot 1...
        As(Bob);
        Assert.True(second.IsEnabledFor(Bob.ToString("N")));
        Assert.False(first.IsEnabledFor("not-a-guid"));
        Assert.False(first.IsEnabledFor(null!));
        Assert.NotEqual(first.Name, second.Name);
    }

    [Fact]
    public async Task Listing_ByAnotherUser_Throws_NeverAnEmptyList_ButHostTasksWithoutUserAreAllowed()
    {
        _slots.Store.GetOrAssign(Alice);
        var channel = Channel(0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.GetChannelItems(new InternalChannelItemQuery { UserId = Bob }, CancellationToken.None));
        Assert.Equal(6, (await channel.GetChannelItems(new InternalChannelItemQuery { UserId = Alice }, CancellationToken.None)).Items.Count);
        Assert.Equal(6, (await channel.GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None)).Items.Count);
    }

    [Fact]
    public async Task UnassignedSlot_NeverLists()
        => await Assert.ThrowsAsync<InvalidOperationException>(() => Channel(1).GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None));

    [Fact]
    public async Task RootFolderIds_AreOpaque_AndDifferPerSlotAndGeneration()
    {
        _slots.Store.GetOrAssign(Alice);
        _slots.Store.GetOrAssign(Bob);
        var alice = (await Channel(0).GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None)).Items.Select(i => i.Id).ToList();
        var bob = (await Channel(1).GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None)).Items.Select(i => i.Id).ToList();

        Assert.All(alice.Concat(bob), id => Assert.Matches("^[0-9a-f]{32}$", id));
        Assert.DoesNotContain("trending", alice);
        Assert.Empty(alice.Intersect(bob));

        _slots.Store.Release(Alice);
        _slots.Store.CompletePurge(0);
        _slots.Store.GetOrAssign(Guid.NewGuid());
        var next = (await Channel(0).GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None)).Items.Select(i => i.Id).ToList();
        Assert.Empty(alice.Intersect(next)); // the new occupant inherits no folder
    }

    [Fact]
    public async Task FolderOfAPreviousGeneration_ListsEmpty()
    {
        _slots.Store.GetOrAssign(Alice);
        var stale = ItemIdentity.ComputeSlotFolderExternalId(TestKeys.Sequential(), "s00g9", "trending");
        var result = await Channel(0).GetChannelItems(new InternalChannelItemQuery { FolderId = stale }, CancellationToken.None);
        Assert.Empty(result.Items);
    }

    [Fact]
    public void CacheKey_DependsOnTheUser_AndOnTheSlotEpoch()
    {
        _slots.Store.GetOrAssign(Alice);
        var channel = Channel(0);
        var alice = channel.GetCacheKey(Alice.ToString("N"));
        Assert.NotEqual(alice, channel.GetCacheKey(Bob.ToString("N")));
        Assert.NotEqual(alice, channel.GetCacheKey(null));
        _slots.Store.BumpCacheEpoch(0);
        Assert.NotEqual(alice, channel.GetCacheKey(Alice.ToString("N")));
    }

    // ----- Ids isolated between users, ownership -----
    [Fact]
    public void Directory_MapsChannels_AndForeignnessFollowsTheOwner()
    {
        _slots.Store.GetOrAssign(Alice);
        _slots.Store.GetOrAssign(Bob);
        var directory = _slots.ChannelDirectory;
        Assert.Equal(ItemIdentity.MaxSlots, directory.ChannelIds.Distinct().Count());
        Assert.Equal(0, directory.SlotOfChannel(directory.ChannelId(0)));
        Assert.Null(directory.SlotOfChannel(directory.LegacyChannelId));
        Assert.False(directory.IsForeign(0, Alice));
        Assert.True(directory.IsForeign(0, Bob));
        Assert.True(directory.IsForeign(0, null)); // API key, anonymous
        Assert.True(directory.IsForeign(5, Alice)); // free slot: nobody's
        Assert.False(directory.IsForeign(null, Bob)); // not a private item
        Assert.NotEqual(directory.VideoId(0, "x"), directory.VideoId(1, "x"));
    }

    private sealed class NoSearches : ISearchClaimSource
    {
        public IReadOnlyList<CatalogEntry> ClaimsForSlot(int slot) => Array.Empty<CatalogEntry>();

        public IReadOnlyList<ChannelCandidate> ChannelsForSlot(int slot) => Array.Empty<ChannelCandidate>();

        public void ForgetSlot(int slot)
        {
        }
    }

    private sealed class NoCatalog : Jellyfin.Plugin.Odysee.Odysee.Abstractions.IOdyseeCatalogApi
    {
        public Task<IReadOnlyList<Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models.OdyseeClaim>> SearchClaimsAsync(Jellyfin.Plugin.Odysee.Odysee.Abstractions.ClaimQuery query, CancellationToken cancellationToken)
            => throw new InvalidOperationException("no Odysee call expected");

        public Task<Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models.OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken)
            => throw new InvalidOperationException("no Odysee call expected");
    }

    private sealed class NoText : Jellyfin.Plugin.Odysee.Odysee.Abstractions.IOdyseeTextSearchApi
    {
        public Task<IReadOnlyList<string>> SearchAsync(string term, int from, int size, CancellationToken cancellationToken)
            => throw new InvalidOperationException("no Odysee call expected");
    }
}
