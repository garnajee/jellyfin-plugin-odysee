using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Security;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Catalog;

/// <summary>ADR-002 §3 and §3 bis: registry, content of the retention folder, recreation and pruning.</summary>
public sealed class RetentionTests : IDisposable
{
    private static readonly string _a = new('a', 40);
    private static readonly string _b = new('b', 40);
    private static readonly string _c = new('c', 40);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "odysee-ret-" + Guid.NewGuid().ToString("N"));
    private readonly FixedTimeProvider _time = new(Claims.Now);
    private readonly FakeHost _host = new();
    private readonly FakeIdentity _identity = new();
    private readonly RecentErrors _errors = new();
    private readonly List<RetentionRegistry> _registries = [];
    private readonly List<RetentionService> _services = [];
    private readonly TestSlots _slots = new();
    private RetentionRegistries? _set;

    public RetentionTests()
    {
        _slots.Store.GetOrAssign(PrivateFixture.Owner); // slot 0
        _host.Owner = PrivateFixture.Owner;
    }

    private string Scope => _slots.Store.Scope(0)!;

    private RetentionRegistries Set => _set ??= new RetentionRegistries(_dir, NullLogger<RetentionRegistry>.Instance);

    private string Ext(string claim) => _identity.GetSlotItemExternalId(Scope, claim);

    public void Dispose()
    {
        foreach (var service in _services)
        {
            service.Dispose();
        }

        foreach (var registry in _registries)
        {
            registry.Dispose();
        }

        _set?.Dispose();
        _slots.Dispose();

        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private RetentionRegistry NewRegistry()
    {
        var registry = new RetentionRegistry(_dir, NullLogger<RetentionRegistry>.Instance);
        _registries.Add(registry);
        return registry;
    }

    private RetentionService NewService(Func<TimeSpan, CancellationToken, Task>? delay = null, HistoryResyncSignal? history = null)
    {
        var service = new RetentionService(
            Set,
            _host,
            _identity,
            new FakeVerifier(),
            DispatchProxy.Create<ILibraryManager, LibraryProxy>(),
            DispatchProxy.Create<IUserDataManager, LibraryProxy>(),
            _slots.ChannelDirectory,
            _errors,
            NullLogger<RetentionService>.Instance,
            _time,
            delay ?? ((_, _) => Task.CompletedTask),
            null,
            history);
        _services.Add(service);
        return service;
    }

    // ----- registry -----
    [Fact]
    public async Task Registry_PersistsClaimsAndGeneration_In0600_WithNoUserId()
    {
        var registry = NewRegistry();
        Assert.True(registry.Touch(_a, _time.Now));
        Assert.False(registry.Touch(_a, _time.Now));
        Assert.Equal(1, registry.NextGeneration());
        await registry.FlushAsync(default);

        var path = Path.Combine(_dir, "retention.json");
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_dir));
        }

        var reloaded = NewRegistry();
        Assert.Equal(new[] { _a }, reloaded.Claims);
        Assert.Equal(1, reloaded.Generation);
        var json = File.ReadAllText(path);
        Assert.DoesNotContain("user", json, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void Registry_IgnoresMalformedClaimIds()
    {
        var registry = NewRegistry();
        Assert.False(registry.Touch("../../etc", _time.Now));
        Assert.False(registry.Touch(_a.ToUpperInvariant(), _time.Now));
        Assert.Empty(registry.Claims);
    }

    [Fact]
    public void Registry_IsCappedAt2000_OldestFirst()
    {
        var registry = NewRegistry();
        for (var i = 0; i < RetentionRegistry.MaxClaims + 5; i++)
        {
            registry.Touch(i.ToString("x40", System.Globalization.CultureInfo.InvariantCulture), _time.Now.AddMinutes(i));
        }

        Assert.Equal(RetentionRegistry.MaxClaims, registry.Claims.Count);
        Assert.False(registry.Contains(0.ToString("x40", System.Globalization.CultureInfo.InvariantCulture)));
        Assert.True(registry.Contains((RetentionRegistry.MaxClaims + 4).ToString("x40", System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void Registry_CorruptFile_IsSetAside_NotOverwrittenSilently()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "retention.json"), "{not json");
        var registry = NewRegistry();
        Assert.Empty(registry.Claims);
        Assert.True(File.Exists(Path.Combine(_dir, "retention.json.corrupt")));
    }

    [Fact]
    public async Task Registries_AreOnePerSlot_InSeparate0600Files_AndDeletable()
    {
        Set.For(0).Touch(_a, _time.Now);
        Set.For(1).Touch(_b, _time.Now);
        await Set.FlushAllAsync(default);
        Assert.True(File.Exists(Path.Combine(_dir, "retention-s00.json")));
        Assert.True(File.Exists(Path.Combine(_dir, "retention-s01.json")));
        Assert.False(Set.For(0).Contains(_b));

        Assert.True(await Set.DeleteAsync(0, default));
        Assert.Empty(Set.For(0).Claims);
        Assert.False(File.Exists(Path.Combine(_dir, "retention-s00.json")));
        Assert.True(Set.For(1).Contains(_b));
    }

    // ----- folder content -----
    private RetentionCatalog NewCatalog(out List<IReadOnlyList<string>> hydrated)
    {
        var calls = new List<IReadOnlyList<string>>();
        hydrated = calls;
        var api = new SpyApi(q =>
        {
            calls.Add(q.ClaimIds);
            return q.ClaimIds.Select(id => Claims.Free(id)).ToList();
        });
        var cache = new BoundedMemoryCache(timeProvider: _time);
        var folderCatalog = new FolderCatalog(api, new NoText(), cache, new FakeSettings(), new ThumbnailUrlCache(cache), _time);
        return new RetentionCatalog(Set, _host, _identity, folderCatalog);
    }

    [Fact]
    public async Task Folder_ListsMissingClaims_AndOwnChildren_ButNeverStealsAnItemFromAnotherParent()
    {
        var registry = Set.For(0);
        registry.Touch(_a, _time.Now); // absent from the database
        registry.Touch(_b, _time.Now); // child of "Retained"
        registry.Touch(_c, _time.Now); // still in "Trending"
        _host.Present[_host.GetVideoId(0, Ext(_b))] = _host.GetKeptFolderId(0);
        _host.Present[_host.GetVideoId(0, Ext(_c))] = Guid.NewGuid();

        var entries = await NewCatalog(out var hydrated).GetEntriesAsync(0, Scope, default);

        Assert.Equal(new[] { _a, _b }.Order(), entries.Select(e => e.Claim.ClaimId!).Order());
        Assert.Equal(new[] { _a, _b }.Order(), Assert.Single(hydrated).Order());
    }

    [Fact]
    public async Task EmptyRegistry_MakesNoOdyseeCall()
    {
        var entries = await NewCatalog(out var hydrated).GetEntriesAsync(0, Scope, default);
        Assert.Empty(entries);
        Assert.Empty(hydrated);
    }

    // ----- service -----
    [Fact]
    public async Task Track_RecordsOnlyTheOwnersAuthenticItemsWithProgress()
    {
        var service = NewService();
        service.Track(0, PrivateFixture.Owner, Ext(_a), _a, resumable: true, played: false, favorite: false);
        service.Track(0, PrivateFixture.Owner, "forged", _b, resumable: true, played: false, favorite: false);
        service.Track(0, PrivateFixture.Owner, Ext(_c), _c, resumable: false, played: false, favorite: false);
        service.Track(0, PrivateFixture.Owner, "ext-x", null, resumable: true, played: false, favorite: false);
        service.Track(0, PrivateFixture.Other, Ext(_c), _c, resumable: true, played: false, favorite: false); // not the owner
        service.Track(1, PrivateFixture.Owner, Ext(_c), _c, resumable: true, played: false, favorite: false); // other slot
        await Set.FlushAllAsync(default);
        Assert.Equal(new[] { _a }, Set.For(0).Claims);
        Assert.Empty(Set.For(1).Claims);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void Track_KeepsResumablePlayedAndFavorite(bool resumable, bool played, bool favorite)
    {
        NewService().Track(0, PrivateFixture.Owner, Ext(_a), _a, resumable, played, favorite);
        Assert.True(Set.For(0).Contains(_a));
    }

    [Fact]
    public async Task Removal_RecreatesInTheBackground_AfterTheDebounce_NeverSynchronously()
    {
        Set.For(0).Touch(_a, _time.Now);
        var release = new TaskCompletionSource();
        var service = NewService((_, _) => release.Task);

        service.OnRemoved(0, Ext(_a), _a);

        Assert.Empty(_host.Refreshes); // the event returns without calling the host
        release.SetResult();
        await service.LastScheduled!;
        Assert.Equal(0, Assert.Single(_host.Refreshes));
    }

    [Fact]
    public async Task Removals_InsideTheDebounce_ShareOneRefresh()
    {
        Set.For(0).Touch(_a, _time.Now);
        Set.For(0).Touch(_b, _time.Now);
        var release = new TaskCompletionSource();
        var service = NewService((_, _) => release.Task);
        service.OnRemoved(0, Ext(_a), _a);
        service.OnRemoved(0, Ext(_b), _b);
        release.SetResult();
        await service.LastScheduled!;
        Assert.Single(_host.Refreshes);

        service.OnRemoved(0, Ext(_a), _a); // second recreation
        await service.LastScheduled!;
        Assert.Equal(2, _host.Refreshes.Count);
    }

    [Fact]
    public void Removal_OfAnItemOutsideTheRegistry_OrForged_OrOfAnotherGeneration_DoesNothing()
    {
        Set.For(0).Touch(_a, _time.Now);
        var service = NewService();
        service.OnRemoved(0, Ext(_b), _b);
        service.OnRemoved(0, "forged", _a);
        service.OnRemoved(0, ItemIdentity.ComputeSlotItemExternalId(TestKeys.Sequential(), "s00g9", _a), _a);
        service.OnRemoved(0, null, null);
        Assert.Null(service.LastScheduled);
        Assert.Empty(_host.Refreshes);
    }

    [Fact]
    public async Task Refresh_IsSuspended_WhenTheIdentityKeyIsUnavailable_OrTheSlotIsFree()
    {
        var service = NewService();
        await service.RefreshAsync(5, "test", default); // free slot
        _identity.IsAvailable = false;
        await service.RefreshAsync(0, "test", default);
        Assert.Empty(_host.Refreshes);
    }

    [Fact]
    public async Task KeptListing_RequestsAHistoryResync_ForThatSlotOnly_AndNeverOnFailure()
    {
        // O2 (v0.3.0 container validation): a video recreated under "Kept" raises no library event (channel item).
        var signal = new HistoryResyncSignal();
        var requested = new List<int>();
        signal.Requested += (_, e) => requested.Add(e.Slot);
        var service = NewService(history: signal);

        await service.RefreshAsync(0, "removed", default);
        Assert.Equal(new[] { 0 }, requested);

        _host.Fail = true;
        await service.RefreshAsync(0, "removed", default);
        Assert.Equal(new[] { 0 }, requested);
    }

    [Fact]
    public async Task HostFailure_IsReportedToTheAdministrator_AndNeverThrows()
    {
        _host.Fail = true;
        await NewService().RefreshAsync(0, "test", default);
        Assert.Equal("retention", Assert.Single(_errors.Snapshot()).Kind);
    }

    [Fact]
    public async Task DailyPrune_UsesOnlyTheOwnersActivity_AndKeepsResumablePlayedFavoriteAndRecentAbsent()
    {
        var registry = Set.For(0);
        foreach (var claim in new[] { _a, _b, _c, new string('d', 40), new string('e', 40) })
        {
            registry.Touch(claim, _time.Now - TimeSpan.FromDays(60));
        }

        registry.Touch(new string('e', 40), _time.Now - TimeSpan.FromDays(2)); // absent from the database, recent
        _host.Activity[_host.GetVideoId(0, Ext(_a))] = new ItemActivity(true, false, false);
        _host.Activity[_host.GetVideoId(0, Ext(_b))] = new ItemActivity(false, true, false);
        _host.Activity[_host.GetVideoId(0, Ext(_c))] = new ItemActivity(false, false, true);
        _host.Activity[_host.GetVideoId(0, Ext(new string('d', 40)))] = new ItemActivity(false, false, false);

        await NewService().PruneAndRefreshAsync(default);

        Assert.Equal(new[] { _a, _b, _c, new string('e', 40) }.Order(), registry.Claims.Order());
        Assert.Equal(0, Assert.Single(_host.Refreshes));
        Assert.All(_host.ActivityOwners, o => Assert.Equal(PrivateFixture.Owner, o));
    }

    [Fact]
    public void ServiceNeverWritesToTheDatabase_ItsHostSurfaceIsReadOnlyPlusTheFolderRefresh()
        => Assert.Equal(
            new[] { "FindOwner", "GetActivity", "GetKeptFolderId", "GetPresence", "GetVideoId", "RefreshKeptAsync" },
            typeof(IRetentionHost).GetMethods().Select(m => m.Name).Order());

    private sealed class FakeVerifier : IItemIdentityVerifier
    {
        public bool IsAuthentic(string? externalId, string? claimId) => false;

        public bool IsAuthentic(string? externalId, string? claimId, string scope)
            => claimId is not null && ItemIdentity.IsKeyedExternalId(externalId)
               && externalId == ItemIdentity.ComputeSlotItemExternalId(TestKeys.Sequential(), scope, claimId);

        public bool IsAuthenticChannelFolder(string? externalId, string? channelClaimId, string scope) => false;

        public bool IsAuthenticSlotFolder(string? externalId, string scope, string folderKey) => false;
    }

    private sealed class FakeHost : IRetentionHost
    {
        public Dictionary<Guid, Guid> Present { get; } = new();

        public Dictionary<Guid, ItemActivity> Activity { get; } = new();

        public List<Guid> ActivityOwners { get; } = new();

        public List<int> Refreshes { get; } = new();

        public bool Fail { get; set; }

        public Guid? Owner { get; set; }

        public Guid GetVideoId(int slot, string externalId) => ItemIdentity.ComputeChannelItemId(externalId, "slot" + slot, ItemIdentity.VideoTypeFullName);

        public Guid GetKeptFolderId(int slot) => new Guid(slot + 1, 0, 0, new byte[8]);

        public ItemPresence GetPresence(Guid itemId) => Present.TryGetValue(itemId, out var parent) ? new ItemPresence(true, parent) : new ItemPresence(false, Guid.Empty);

        public ItemActivity? GetActivity(Guid itemId, Guid ownerId, DateTimeOffset playedSince)
        {
            ActivityOwners.Add(ownerId);
            return Activity.TryGetValue(itemId, out var activity) ? activity : null;
        }

        public Guid? FindOwner(int slot) => slot == 0 ? Owner : null;

        public Task<int> RefreshKeptAsync(int slot, CancellationToken cancellationToken)
        {
            if (Fail)
            {
                throw new InvalidOperationException("boom");
            }

            Refreshes.Add(slot);
            return Task.FromResult(1);
        }
    }

    private sealed class SpyApi : IOdyseeCatalogApi
    {
        private readonly Func<ClaimQuery, IReadOnlyList<OdyseeClaim>> _respond;

        public SpyApi(Func<ClaimQuery, IReadOnlyList<OdyseeClaim>> respond) => _respond = respond;

        public Task<IReadOnlyList<OdyseeClaim>> SearchClaimsAsync(ClaimQuery query, CancellationToken cancellationToken) => Task.FromResult(_respond(query));

        public Task<OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class NoText : IOdyseeTextSearchApi
    {
        public Task<IReadOnlyList<string>> SearchAsync(string term, int from, int size, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
    }
}
