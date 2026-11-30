using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Odysee.Caching;
using Jellyfin.Plugin.Odysee.Catalog;
using Jellyfin.Plugin.Odysee.Diagnostics;
using Jellyfin.Plugin.Odysee.Domain;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions;
using Jellyfin.Plugin.Odysee.Odysee.Abstractions.Models;
using Jellyfin.Plugin.Odysee.Search;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Odysee.Tests.Search;

/// <summary>Search lifecycle (ADR-002 §7, §8): quotas, identity, term, cancellation, purge.</summary>
public class SearchLifecycleTests
{
    private const string Secret = "secret-term-xyz";
    private static readonly Guid Alice = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Bob = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentBag<(LogLevel Level, string Text)> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Lines.Add((logLevel, formatter(state, exception) + " " + exception));
    }

    private sealed class FakeCatalog : IOdyseeCatalogApi
    {
        public Func<ClaimQuery, IReadOnlyList<OdyseeClaim>> Respond { get; set; } = q => q.ClaimIds.Select(i => Claims.Free(i)).ToList();

        public Task<IReadOnlyList<OdyseeClaim>> SearchClaimsAsync(ClaimQuery query, CancellationToken cancellationToken) => Task.FromResult(Respond(query));

        public Task<OdyseeClaim?> ResolveAsync(string lbryUrl, CancellationToken cancellationToken) => Task.FromResult<OdyseeClaim?>(null);
    }

    private sealed class FakeText : IOdyseeTextSearchApi
    {
        private int _calls;

        public Task? Gate { get; set; }

        public bool Throw { get; set; }

        public int Calls => _calls;

        public string[] Ids { get; set; } = Array.Empty<string>();

        public async Task<IReadOnlyList<string>> SearchAsync(string term, int from, int size, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            if (Gate is not null)
            {
                await Gate.ConfigureAwait(false);
            }

            return Throw ? throw new OdyseeApiException(OdyseeApiErrorKind.Http, "GET https://lighthouse/search?s=" + term) : Ids;
        }
    }

    private sealed class FakeHost : ISearchHost
    {
        private readonly SearchFolderStore _store;

        public FakeHost(SearchFolderStore store) => _store = store;

        public Dictionary<Guid, Guid> Existing { get; } = new();

        public List<string> Listed { get; } = new();

        public System.Collections.Concurrent.ConcurrentQueue<Guid> Refreshed { get; } = new(); // called in parallel (RefreshParallelism)

        public HashSet<Guid> Hidden { get; } = new();

        public bool ThrowOnVisible { get; set; }

        public static string ScopeFor(int slot) => ItemIdentity.SlotScope(slot, 1);

        public int? SlotOf(Guid userId) => userId == Alice ? 0 : userId == Bob ? 1 : 2;

        public string? ScopeOf(int slot) => ScopeFor(slot);

        public Guid GetVideoId(int slot, string externalId) => ItemIdentity.ComputeChannelItemId(externalId, "slot" + slot, ItemIdentity.VideoTypeFullName);

        public Guid GetSearchFolderId(int slot) => new(slot + 1, 0, 0, new byte[8]);

        public ItemPresence GetPresence(Guid itemId) => Existing.TryGetValue(itemId, out var parent) ? new ItemPresence(true, parent) : new ItemPresence(false, Guid.Empty);

        public Task<IReadOnlyList<Guid>> ListSearchFolderAsync(int slot, CancellationToken cancellationToken)
        {
            Listed.Add(slot.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var claims = _store.ClaimsForSlot(slot);
            return Task.FromResult<IReadOnlyList<Guid>>(claims.Select(c => GetVideoId(slot, new FakeIdentity().GetSlotItemExternalId(ScopeFor(slot), c.Claim.ClaimId!))).ToList());
        }

        public Task RefreshAsync(Guid itemId, CancellationToken cancellationToken)
        {
            Refreshed.Enqueue(itemId);
            return Task.CompletedTask;
        }

        public bool IsVisibleTo(Guid userId) => ThrowOnVisible ? throw new InvalidOperationException("boom " + Secret) : !Hidden.Contains(userId);
    }

    private sealed class FakeChannelPlaylistHost : IChannelPlaylistHost
    {
        public ConcurrentQueue<(Guid Id, string Name)> Created { get; } = new();

        public int Listed { get; private set; }

        public Task<Guid> CreateAsync(Guid owner, int slot, string claimId, string name)
        {
            var id = Guid.NewGuid();
            Created.Enqueue((id, name));
            return Task.FromResult(id);
        }

        public ChannelPlaylistState GetState(Guid playlistId, Guid owner, int slot) => ChannelPlaylistState.Owned;

        public bool Delete(Guid playlistId) => true;

        public Task<IReadOnlyList<Guid>> ListChannelVideosAsync(int slot, string foundFolderExternalId, string folderExternalId, CancellationToken cancellationToken)
        {
            Listed++;
            return Task.FromResult<IReadOnlyList<Guid>>(Array.Empty<Guid>());
        }

        public Task AddAsync(Guid playlistId, Guid owner, int slot, IReadOnlyList<Guid> items) => Task.CompletedTask;
    }

    private sealed class NoFavorites : IChannelFavoritesHost
    {
        public Guid? OwnerOf(int slot) => null;

        public bool? IsFavorite(int slot, Guid owner, string folderExternalId) => null;

        public Task<bool> MirrorFavoriteAsync(int slot, Guid owner, string folderExternalId, bool fromPlaylist, bool favorite, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class FakePrincipal : ISearchPrincipalAccessor
    {
        public Guid? User { get; set; }

        public Guid? GetPrincipalUserId() => User;

        public Guid? Resolve(out string reason)
        {
            reason = User is null ? "fake" : "session";
            return User;
        }
    }

    private sealed class Rig
    {
        public FixedTimeProvider Time { get; } = new(Claims.Now);

        public FakeKeyStore Keys { get; } = new();

        public FakeText Text { get; } = new();

        public FakeCatalog Catalog { get; } = new();

        public CapturingLogger<OdyseeSearchProvider> ProviderLog { get; } = new();

        public CapturingLogger<SearchMaterializer> MaterializerLog { get; } = new();

        public BoundedMemoryCache Cache { get; }

        public SearchFolderStore Store { get; }

        public FakeHost Host { get; }

        public FakePrincipal Principal { get; } = new();

        public OdyseeSearchProvider Provider { get; }

        public PluginMetrics Metrics { get; } = new();

        public FakeSettings Settings { get; } = new();

        public Catalog.CreatorFoldersTests.FakeChannelSearch ChannelSearch { get; } = new();

        public ChannelRegistries Registries { get; } = new(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "odysee-rig-" + Guid.NewGuid().ToString("N")), NullLogger<ChannelRegistry>.Instance);

        public TestSlots? Slots { get; private set; }

        public FakeChannelPlaylistHost PlaylistHost { get; } = new();

        public ChannelPlaylists? Playlists { get; private set; }

        public Rig(TimeSpan? wait = null, bool withPlaylists = false)
        {
            if (withPlaylists)
            {
                Slots = new TestSlots(capacity: 2);
                Assert.Equal(0, Slots.Store.GetOrAssign(Alice)); // same slot as FakeHost.SlotOf(Alice)
                Playlists = new ChannelPlaylists(Slots.Store, new Lazy<IChannelPlaylistHost>(() => PlaylistHost), null, NullLogger<ChannelPlaylists>.Instance, Time);
            }

            Cache = new BoundedMemoryCache(timeProvider: Time);
            Store = new SearchFolderStore(Keys, Time);
            Host = new FakeHost(Store);
            var thumbs = new ThumbnailUrlCache(Cache);
            var folder = new FolderCatalog(Catalog, Text, Cache, new FakeSettings(), thumbs, Time);
            var channels = new ChannelCatalog(Catalog, ChannelSearch, Cache, thumbs);
            var creators = new CreatorFolders(Registries, folder, channels, new FakeIdentity(), new NoFavorites(), Store, Time);
            var materializer = new SearchMaterializer(folder, Host, new FakeIdentity(), Metrics, MaterializerLog, channels, creators, Playlists);
            Provider = new OdyseeSearchProvider(Store, materializer, Host, Principal, new FakeIdentity(), null!, Metrics, ProviderLog, Time, wait ?? TimeSpan.FromSeconds(5), Settings);
        }

        public static string Id(char c) => new(c, 40);

        /// <summary>Search WITH the <c>ody: </c> prefix (v0.2.0 step B).</summary>
        public Task<IReadOnlyList<SearchResult>> Search(Guid user, string term, CancellationToken ct = default)
            => Provider.SearchAsync(new SearchProviderQuery { SearchTerm = "ody: " + term, UserId = user }, ct);

        /// <summary>Search as typed, without an added prefix.</summary>
        public Task<IReadOnlyList<SearchResult>> SearchRaw(Guid user, string term, CancellationToken ct = default)
            => Provider.SearchAsync(new SearchProviderQuery { SearchTerm = term, UserId = user }, ct);
    }

    [Fact]
    public async Task Search_ReturnsCreatedItems_RefreshedBeforeReturning_InRelevanceOrder()
    {
        var rig = new Rig();
        rig.Text.Ids = new[] { Rig.Id('b'), Rig.Id('a'), Rig.Id('c') };
        rig.Principal.User = Alice;
        var existing = rig.Host.GetVideoId(0, new FakeIdentity().GetSlotItemExternalId(FakeHost.ScopeFor(0), Rig.Id('a')));
        rig.Host.Existing[existing] = Guid.NewGuid(); // already in the "Trending" folder of Alice's channel

        var results = await rig.Search(Alice, "linux");

        Assert.Equal(3, results.Count);
        Assert.Equal(existing, results[1].ItemId);
        Assert.Equal(2, rig.Host.Refreshed.Count);
        Assert.DoesNotContain(existing, rig.Host.Refreshed);
        Assert.True(results[0].Score > results[1].Score);
    }

    [Fact]
    public async Task Provider_IsExternal_SoAnotherExternalSearchPluginNeverDropsItsResults()
    {
        // v0.4.2 (Meilisearch compatibility): SearchManager v12.4 drops every internal result as soon as one external
        // provider answers. Registered as external only (never both: it would be called twice).
        var rig = new Rig();
        Assert.IsAssignableFrom<IExternalSearchProvider>(rig.Provider);
        Assert.False(typeof(IInternalSearchProvider).IsAssignableFrom(typeof(OdyseeSearchProvider)));
        rig.Text.Ids = new[] { Rig.Id('b'), Rig.Id('a') };
        rig.Principal.User = Alice;

        var direct = await rig.Search(Alice, "linux");
        var streamed = new List<SearchResult>();
        await foreach (var result in ((IExternalSearchProvider)rig.Provider).SearchAsync(new SearchProviderQuery { SearchTerm = "ody: linux", UserId = Alice }, CancellationToken.None))
        {
            streamed.Add(result);
        }

        Assert.Equal(direct.Select(r => r.ItemId), streamed.Select(r => r.ItemId));

        // Above the 0-100 scale of the other providers: merged by score and cut at the limit, the Odysee results of an
        // explicitly prefixed search come first.
        Assert.All(streamed, r => Assert.True(r.Score > 100f));
    }

    [Fact]
    public async Task Term_IsNeverInFolderIdCacheKeyOrLogs_EvenWhenOdyseeFails()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Text.Throw = true;
        await rig.Search(Alice, Secret);
        rig.Text.Throw = false;
        rig.Text.Ids = new[] { Rig.Id('a') };
        await rig.Search(Alice, Secret + "2");

        Assert.DoesNotContain(rig.Host.Listed, e => e.Contains(Secret, StringComparison.OrdinalIgnoreCase));
        Assert.All(rig.Host.Listed, e => Assert.Equal("0", e)); // "Search" folder of Alice's slot
        Assert.All(rig.ProviderLog.Lines.Concat(rig.MaterializerLog.Lines), l => Assert.DoesNotContain(Secret, l.Text, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(rig.MaterializerLog.Lines, l => l.Level == LogLevel.Warning);

        // Cache key: fingerprint only. The plain term finds nothing, the fingerprint does.
        Assert.True(rig.Store.TryFingerprint(Guid.Empty, Secret.ToLowerInvariant() + "2", out _, out var termKey));
        Assert.True(rig.Cache.TryGet("odysee:search:u:20:" + termKey, out IReadOnlyList<CatalogEntry>? cached));
        Assert.NotNull(cached);
        Assert.False(rig.Cache.TryGet("odysee:search:u:20:" + Secret + "2", out IReadOnlyList<CatalogEntry>? clear));
        Assert.Null(clear);
    }

    [Fact]
    public async Task Cancellation_DuringWait_DoesNotThrow_LogsNoTerm_KeepsMaterializing_AndNextCallReusesIt()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        var gate = new TaskCompletionSource();
        rig.Text.Gate = gate.Task;
        rig.Text.Ids = new[] { Rig.Id('a'), Rig.Id('b') };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var first = await rig.Search(Alice, Secret, cts.Token);

        Assert.Empty(first);
        Assert.DoesNotContain(rig.ProviderLog.Lines.Concat(rig.MaterializerLog.Lines), l => l.Level >= LogLevel.Warning && l.Text.Contains(Secret, StringComparison.OrdinalIgnoreCase));

        // The in-flight entry was not removed: a second call during materialization does not restart it.
        var second = rig.Search(Alice, Secret);
        gate.SetResult();
        Assert.Equal(2, (await second).Count);
        Assert.Equal(1, rig.Text.Calls);
        Assert.Equal(2, (await rig.Search(Alice, Secret)).Count);
        Assert.Equal(1, rig.Text.Calls);
        Assert.Single(rig.Host.Listed);
    }

    [Fact]
    public async Task Wait_IsBounded_AndReturnsPartialList()
    {
        var rig = new Rig(TimeSpan.FromMilliseconds(150));
        rig.Principal.User = Alice;
        rig.Text.Gate = new TaskCompletionSource().Task;
        var started = DateTime.UtcNow;

        var results = await rig.Search(Alice, "linux");

        Assert.Empty(results);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Search_NeverThrows_OnNullQueryHostFailureOrPreCancelledToken()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        Assert.Empty(await rig.Provider.SearchAsync(null!, CancellationToken.None));
        rig.Host.ThrowOnVisible = true;
        Assert.Empty(await rig.Search(Alice, Secret));
        rig.Host.ThrowOnVisible = false;
        rig.Text.Ids = new[] { Rig.Id('a') };
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        _ = await rig.Search(Alice, "linux", cancelled.Token);
        Assert.DoesNotContain(rig.ProviderLog.Lines, l => l.Text.Contains(Secret, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Identity_RequestedUserDifferentFromPrincipal_ApiKey_OrNoContext_GetsNothing_OwnerSearchGoesToHisSlot()
    {
        var rig = new Rig();
        rig.Text.Ids = new[] { Rig.Id('a') };

        rig.Principal.User = Alice; // administrator Alice, userId=Bob
        Assert.Empty(await rig.Search(Bob, "linux"));
        rig.Principal.User = null; // API key or no context
        Assert.Empty(await rig.Search(Bob, "linux2"));
        Assert.Empty(rig.Host.Listed);
        Assert.Equal(0, rig.Text.Calls);

        rig.Principal.User = Bob;
        Assert.Single(await rig.Search(Bob, "linux3"));
        Assert.Equal(new[] { "1" }, rig.Host.Listed);
        Assert.Single(rig.Store.ClaimsForSlot(1));
        Assert.Empty(rig.Store.ClaimsForSlot(0)); // nothing for Alice
    }

    [Fact]
    public async Task UserWithoutChannelAccess_GetsNothing_AndNothingIsMaterialized()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Host.Hidden.Add(Alice);
        rig.Text.Ids = new[] { Rig.Id('a') };

        Assert.Empty(await rig.Search(Alice, "linux"));
        Assert.Equal(0, rig.Text.Calls);

        // Principal visible but requested user hidden: refused too.
        rig.Host.Hidden.Clear();
        rig.Host.Hidden.Add(Bob);
        Assert.Empty(await rig.Search(Bob, "linux"));
        Assert.Equal(0, rig.Text.Calls);
    }

    [Fact]
    public void NewTermQuota_PerUser_AnonymousGlobal_AndWindow()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var store = new SearchFolderStore(new FakeKeyStore(), time);
        for (var i = 0; i < SearchFolderStore.NewTermsPerUser; i++)
        {
            Assert.True(store.Acquire(Alice, "term" + i, "term" + i).Created);
        }

        var refused = store.Acquire(Alice, "another", "another");
        Assert.True(refused.Refused);
        Assert.Null(refused.Entry);
        Assert.True(store.Acquire(Bob, "another", "another").Created); // independent quota
        Assert.False(store.Acquire(Alice, "term0", "term0").Refused); // already cached: does not count

        time.Now = time.Now.AddMinutes(10).AddSeconds(1);
        Assert.True(store.Acquire(Alice, "another", "another").Created);

        for (var i = 0; i < SearchFolderStore.NewTermsAnonymous; i++)
        {
            Assert.True(store.Acquire(Guid.Empty, "anon" + i, "anon" + i).Created);
        }

        Assert.True(store.Acquire(Guid.Empty, "anon-more", "anon-more").Refused);
    }

    [Fact]
    public void FolderQuota_TenPerUser_FiftyTotal_EvictsLeastRecentlyUsed()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var store = new SearchFolderStore(new FakeKeyStore(), time);
        var first = new List<SearchEntry>();
        for (var i = 0; i < 12; i++)
        {
            var entry = store.Acquire(Alice, "t" + i, "t" + i).Entry!;
            entry.Done.TrySetResult();
            first.Add(entry);
            time.Now = time.Now.AddMinutes(2);
        }

        Assert.DoesNotContain(first[0].ExternalId, store.LiveExternalIds());
        Assert.Equal(10, store.Count);
        Assert.Null(store.Resolve(first[0].Fingerprint + ":" + first[0].Nonce));
        Assert.NotNull(store.Resolve(first[11].Fingerprint + ":" + first[11].Nonce));

        var users = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToList();
        for (var round = 0; round < 10; round++)
        {
            foreach (var user in users)
            {
                store.Acquire(user, "r" + round, "r" + round).Entry!.Done.TrySetResult();
            }

            time.Now = time.Now.AddMinutes(2);
        }

        Assert.Equal(SearchFolderStore.FoldersTotal, store.Count);
    }

    [Fact]
    public async Task Purge_RelistsTheSearchFolder_OnlyWhenTheLiveSearchesOfASlotChange()
    {
        var time = new FixedTimeProvider(Claims.Now);
        var store = new SearchFolderStore(new FakeKeyStore(), time);
        var host = new FakeHost(store);
        using var slots = new TestSlots();
        Assert.Equal(0, slots.Store.GetOrAssign(Alice));
        store.Acquire(Alice, "live", "live", 0).Entry!.Done.TrySetResult();
        var purge = new SearchPurgeService(store, host, slots.Store, NullLogger<SearchPurgeService>.Instance, time);

        Assert.Equal(1, await purge.PurgeOnceAsync(default)); // first pass (after a restart: purge everything)
        Assert.Equal(0, await purge.PurgeOnceAsync(default)); // nothing changed

        time.Now = time.Now.AddMinutes(61); // search expired
        Assert.Equal(1, await purge.PurgeOnceAsync(default));
        Assert.Empty(store.ClaimsForSlot(0));
        Assert.Equal(new[] { "0", "0" }, host.Listed);
    }

    [Fact]
    public async Task StaleTermRecreated_KeepsItsResultsInTheSearchFolder()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Text.Ids = new[] { Rig.Id('a') };
        var first = Assert.Single(await rig.Search(Alice, "linux"));
        rig.Host.Existing[first.ItemId] = rig.Host.GetSearchFolderId(0); // created under the "Search" folder
        rig.Time.Now = rig.Time.Now.AddMinutes(6);

        var second = Assert.Single(await rig.Search(Alice, "linux"));

        Assert.Equal(first.ItemId, second.ItemId);
        Assert.Single(rig.Host.Listed); // already present: no new listing
        Assert.Single(rig.Store.ClaimsForSlot(0)); // kept by the new entry, no duplicate
    }

    [Fact]
    public void SearchKeyUnavailable_MeansNoSearch()
    {
        var keys = new FakeKeyStore { NextStatus = Jellyfin.Plugin.Odysee.Security.KeyLoadStatus.Corrupt };
        var store = new SearchFolderStore(keys, new FixedTimeProvider(Claims.Now));
        Assert.Null(store.Acquire(Alice, "linux", "linux").Entry);
    }

    [Theory]
    [InlineData("https://odysee.com/@chan:3/video-name:a", "lbry://@chan#3/video-name#a")]
    [InlineData("https://www.odysee.com/video:a", "lbry://video#a")]
    [InlineData("lbry://@chan#3/video#a", "lbry://@chan#3/video#a")]
    [InlineData("https://odysee.com/$/following", null)]
    [InlineData("https://evil.example/@chan:3/v:a", null)]
    [InlineData("linux mint", null)]
    public void UrlSearch_ConvertsOdyseeUrls(string term, string? expected)
        => Assert.Equal(expected, FolderCatalog.TryToLbryUrl(term));

    [Fact]
    public async Task ClaimIdSearch_UsesClaimSearchByIds_NotLighthouse()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;

        var results = await rig.Search(Alice, Rig.Id('d'));

        Assert.Single(results);
        Assert.Equal(0, rig.Text.Calls);
    }

    [Fact]
    public async Task Materialization_ShowsPaidAsUnavailable_ExcludesMature()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        var paid = Claims.Free(Rig.Id('c'));
        paid.Value!.Fee = Claims.Fee("\"1\"");
        var mature = Claims.Free(Rig.Id('e'));
        mature.Value!.Tags = new List<string> { "mature" };
        rig.Catalog.Respond = _ => new[] { paid, mature, Claims.Free(Rig.Id('a')) };
        rig.Text.Ids = new[] { paid.ClaimId!, mature.ClaimId!, Rig.Id('a') };

        var results = await rig.Search(Alice, "linux");

        Assert.Equal(2, results.Count);
        Assert.Equal(2, rig.Store.ClaimsForSlot(0).Count);
    }

    [Fact]
    public void ProviderAndMaterializerGraph_NeverInjectsChannelManager()
    {
        foreach (var type in new[] { typeof(OdyseeSearchProvider), typeof(SearchMaterializer), typeof(SearchFolderStore), typeof(SearchHost), typeof(SearchPurgeService) })
        {
            foreach (var parameter in type.GetConstructors().SelectMany(c => c.GetParameters()))
            {
                Assert.NotEqual(typeof(MediaBrowser.Controller.Channels.IChannelManager), parameter.ParameterType);
            }
        }
    }

    [Fact]
    public void Registrator_RegistersSearchServices_ButNotTheProviderItself()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        new PluginServiceRegistrator().RegisterServices(services, null!);
        var registered = services.Select(d => d.ServiceType).ToHashSet();
        foreach (var type in new[] { typeof(SearchFolderStore), typeof(ISearchClaimSource), typeof(ISearchHost), typeof(ISearchPrincipalAccessor), typeof(SearchMaterializer) })
        {
            Assert.Contains(type, registered);
        }

        Assert.DoesNotContain(typeof(OdyseeSearchProvider), registered);
        Assert.DoesNotContain(typeof(ISearchProvider), registered);
    }

    // ----- "ody:" prefix (v0.2.0 step B) -----
    [Theory]
    [InlineData("ody: linux", "linux")]
    [InlineData("ody:linux", "linux")]
    [InlineData("  ODY :  Linux Mint ", "Linux Mint")]
    [InlineData("Ody:https://odysee.com/@x:1/y:2", "https://odysee.com/@x:1/y:2")]
    [InlineData("linux", null)]
    [InlineData("nobody: linux", null)]
    [InlineData("ody linux", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void StripPrefix_IsCaseInsensitive_AndToleratesSpaces(string? term, string? expected)
        => Assert.Equal(expected, OdyseeSearchProvider.StripPrefix(term, "ody:"));

    [Theory]
    [InlineData("linux")]
    [InlineData("Linux Mint")]
    [InlineData("ody:")]
    [InlineData("ody: li")]
    public async Task WithoutPrefixOrWithATooShortTerm_NoOdyseeCall_NoEntry_NoQuota(string term)
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Text.Ids = new[] { Rig.Id('a') };

        Assert.Empty(await rig.SearchRaw(Alice, term));

        Assert.Equal(0, rig.Text.Calls);
        Assert.Equal(0, rig.ChannelSearch.Calls);
        Assert.Equal(0, rig.Store.Count);
        Assert.Empty(rig.Host.Listed);
        Assert.Equal(0, rig.Metrics.Snapshot().Counters[PluginCounter.SearchQuotaRefused]);
    }

    [Fact]
    public void CanSearch_IsFalseWithoutThePrefix_AndCountsTheMiss()
    {
        var rig = new Rig();
        Assert.False(rig.Provider.CanSearch(new SearchProviderQuery { SearchTerm = "linux", UserId = Alice }));
        Assert.False(rig.Provider.CanSearch(new SearchProviderQuery { SearchTerm = "linux mint", UserId = Alice }));
        Assert.False(rig.Provider.CanSearch(new SearchProviderQuery { SearchTerm = "   ", UserId = Alice }));
        Assert.Equal(2, rig.Metrics.Snapshot().Counters[PluginCounter.SearchPrefixMiss]);
        Assert.True(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "ODY:linux", UserId = Alice }, _ => false, "ody:"));
        Assert.False(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "linux", UserId = Alice }, _ => false, "ody:"));
    }

    [Fact]
    public async Task DisabledOrOtherPrefix_IsHonoured()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Text.Ids = new[] { Rig.Id('a') };
        rig.Settings.OdyseeSearchEnabled = false;
        Assert.Empty(await rig.Search(Alice, "linux"));
        Assert.False(rig.Provider.CanSearch(new SearchProviderQuery { SearchTerm = "ody: linux", UserId = Alice }));
        Assert.Equal(0, rig.Text.Calls);

        rig.Settings.OdyseeSearchEnabled = true;
        rig.Settings.SearchPrefix = "o:";
        Assert.Empty(await rig.Search(Alice, "linux")); // "ody: linux" does not start with "o:"
        Assert.Equal(0, rig.Text.Calls);
        Assert.Single(await rig.SearchRaw(Alice, "O: linux"));
        Assert.Equal(1, rig.Text.Calls);
    }

    // ----- channel-only search (v0.4.0, "ody-chan:") -----
    private static async Task WaitForCompletion(Rig rig, int slot)
    {
        // The channel-only search returns at once: wait for its background materialization (completed entries only).
        for (var i = 0; i < 500 && rig.Store.LiveSignature(slot).Length == 0; i++)
        {
            await Task.Delay(10);
        }

        Assert.NotEmpty(rig.Store.LiveSignature(slot));
    }

    private static OdyseeClaim Channel(string id, string title)
        => new() { ClaimId = id, Name = "@" + title, ValueType = "channel", Value = new ClaimValue { Title = title } };

    [Fact]
    public async Task ChannelPrefix_SearchesChannelsOnly_OneLighthouseChannelCall_NoVideoAtAll()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Text.Ids = new[] { Rig.Id('a') }; // would be a video: must never be searched
        var channelId = Rig.Id('c');
        rig.ChannelSearch.Ids = new[] { channelId };
        var hydrated = new List<string>();
        rig.Catalog.Respond = q =>
        {
            lock (hydrated)
            {
                hydrated.AddRange(q.ClaimIds);
            }

            return q.ClaimIds.Select(i => i == channelId ? Channel(i, "Linux") : Claims.Free(i)).ToList();
        };

        var results = await rig.SearchRaw(Alice, "ody-chan: linux");
        await WaitForCompletion(rig, 0);

        Assert.Empty(results); // the Web search never shows channel folders (spike v0.4): nothing returned
        Assert.Equal(0, rig.Text.Calls); // no video search
        Assert.Equal(1, rig.ChannelSearch.Calls); // one lighthouse claimType=channel call
        Assert.Equal(new[] { channelId }, hydrated); // only the channel was hydrated, never a video
        Assert.Empty(rig.Store.ClaimsForSlot(0)); // no video in the "Search" folder
        Assert.Equal(channelId, Assert.Single(rig.Store.ChannelsForSlot(0)).ClaimId); // in "Found channels"
        Assert.Equal("Linux", rig.Registries.For(0).Find(channelId)!.Title); // can receive the heart (Subscriptions)
        Assert.Empty(rig.Host.Refreshed);
        Assert.Equal(new[] { "0" }, rig.Host.Listed); // the "Search" folder of Alice's slot, re-read for "Found channels"
        Assert.Equal(1, rig.Metrics.Snapshot().Counters[PluginCounter.SearchChannelsFound]);
    }

    [Fact]
    public async Task ChannelPrefix_UnlistableChannels_AreLeftOut()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        var mature = Rig.Id('m');
        rig.ChannelSearch.Ids = new[] { mature };
        rig.Catalog.Respond = q => q.ClaimIds.Select(i => new OdyseeClaim
        {
            ClaimId = i,
            Name = "@adult",
            ValueType = "channel",
            Value = new ClaimValue { Title = "Adult", Tags = new List<string> { "mature" } },
        }).ToList();

        Assert.Empty(await rig.SearchRaw(Alice, "ody-chan: adult"));
        await WaitForCompletion(rig, 0);

        Assert.Empty(rig.Store.ChannelsForSlot(0)); // ClaimAccessGuard.IsListableChannel
        Assert.Empty(rig.Host.Listed);
    }

    [Fact]
    public async Task GeneralAndChannelPrefixes_UseSeparateFolders_ForTheSameTerm()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Text.Ids = new[] { Rig.Id('a') };
        var channelId = Rig.Id('c');
        rig.ChannelSearch.Ids = new[] { channelId };
        rig.Catalog.Respond = q => q.ClaimIds.Select(i => i == channelId ? Channel(i, "Linux") : Claims.Free(i)).ToList();

        Assert.Single(await rig.SearchRaw(Alice, "ody: linux")); // unchanged: videos (and channels in "Found channels")
        Assert.Empty(await rig.SearchRaw(Alice, "ODY-CHAN:Linux"));
        await WaitForCompletion(rig, 0);

        Assert.Equal(2, rig.Store.Count); // never the general entry for a channel-only query
        Assert.Equal(1, rig.Text.Calls);
        Assert.Equal(1, rig.ChannelSearch.Calls); // the channel results of the same term are cached (5 min)
        Assert.Single(rig.Store.ClaimsForSlot(0));
        Assert.Single(rig.Store.ChannelsForSlot(0));
    }

    private static readonly Jellyfin.Data.Enums.BaseItemKind[] WebSearchTypes =
    {
        // Default query of the Jellyfin Web 12.4 search page (search chunk, recorded in the v0.4.1 spike).
        Jellyfin.Data.Enums.BaseItemKind.Movie, Jellyfin.Data.Enums.BaseItemKind.Series, Jellyfin.Data.Enums.BaseItemKind.Episode,
        Jellyfin.Data.Enums.BaseItemKind.Playlist, Jellyfin.Data.Enums.BaseItemKind.MusicAlbum, Jellyfin.Data.Enums.BaseItemKind.Audio,
        Jellyfin.Data.Enums.BaseItemKind.TvChannel, Jellyfin.Data.Enums.BaseItemKind.PhotoAlbum, Jellyfin.Data.Enums.BaseItemKind.Photo,
        Jellyfin.Data.Enums.BaseItemKind.AudioBook, Jellyfin.Data.Enums.BaseItemKind.Book, Jellyfin.Data.Enums.BaseItemKind.BoxSet,
    };

    [Fact]
    public async Task ChannelPrefix_ReturnsOnePrivatePlaylistPerChannel_InRelevanceOrder_WithoutFillingThem()
    {
        var rig = new Rig(withPlaylists: true);
        rig.Principal.User = Alice;
        var first = Rig.Id('c');
        var second = Rig.Id('d');
        rig.ChannelSearch.Ids = new[] { first, second };
        rig.Catalog.Respond = q => q.ClaimIds.Select(i => Channel(i, i == first ? "Linux One" : "Linux Two")).ToList();

        var results = await rig.Provider.SearchAsync(new SearchProviderQuery { SearchTerm = "ody-chan: linux", UserId = Alice, IncludeItemTypes = WebSearchTypes }, CancellationToken.None);

        var created = rig.PlaylistHost.Created.ToArray();
        Assert.Equal(new[] { "Linux One", "Linux Two" }, created.Select(c => c.Name)); // channel titles
        Assert.Equal(created.Select(c => c.Id), results.Select(r => r.ItemId));         // relevance order
        Assert.True(results[0].Score > results[1].Score);
        Assert.Equal(0, rig.PlaylistHost.Listed);                                       // filled only when opened
        Assert.Equal(0, rig.Text.Calls);                                                // never a video search
        Assert.All(created, c => Assert.Equal(0, rig.Slots!.Store.SlotOfPlaylist(c.Id)));
        Assert.Equal(2, rig.Store.ChannelsForSlot(0).Count);                            // still under Found channels
        rig.Slots!.Dispose();
    }

    [Fact]
    public void ChannelPrefix_AnswersOnlyTheRequestsThatShowPlaylists_AndVideoPrefixIsUnchanged()
    {
        bool Eligible(string term, Jellyfin.Data.Enums.BaseItemKind[] types, Jellyfin.Data.Enums.MediaType[] media)
        {
            var rig = new Rig();
            var prefix = rig.Provider.MatchPrefix(term, out var channelsOnly)!;
            return OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = term, UserId = Alice, IncludeItemTypes = types, MediaTypes = media }, _ => false, prefix, channelsOnly);
        }

        var none = Array.Empty<Jellyfin.Data.Enums.BaseItemKind>();
        var video = new[] { Jellyfin.Data.Enums.MediaType.Video };

        // Jellyfin Web 12.4: the default query (types, no media type) and the "Videos" query (no type, media type Video).
        Assert.True(Eligible("ody-chan: linux", WebSearchTypes, Array.Empty<Jellyfin.Data.Enums.MediaType>()));
        Assert.False(Eligible("ody-chan: linux", none, video));                         // would show the playlists twice
        Assert.False(Eligible("ody-chan: linux", none, Array.Empty<Jellyfin.Data.Enums.MediaType>()));      // not explicitly playlists
        Assert.False(Eligible("ody-chan: linux", new[] { Jellyfin.Data.Enums.BaseItemKind.Video }, Array.Empty<Jellyfin.Data.Enums.MediaType>()));
        Assert.True(Eligible("ody: linux", none, video));
        Assert.False(Eligible("ody: linux", WebSearchTypes, Array.Empty<Jellyfin.Data.Enums.MediaType>()));
    }

    [Theory]
    [InlineData("linux")]
    [InlineData("chan: linux")]
    [InlineData("ody-chan linux")]
    [InlineData("ody-chan: li")]
    [InlineData("odychan: linux")]
    public async Task WithoutEitherPrefix_NoOdyseeCall(string term)
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Text.Ids = new[] { Rig.Id('a') };
        rig.ChannelSearch.Ids = new[] { Rig.Id('c') };

        Assert.Empty(await rig.SearchRaw(Alice, term));

        Assert.Equal(0, rig.Text.Calls);
        Assert.Equal(0, rig.ChannelSearch.Calls);
        Assert.Equal(0, rig.Store.Count);
    }

    [Fact]
    public void ChannelPrefix_IsMatched_WithTheSameEligibility_AndNeverCountedAsAMiss()
    {
        var rig = new Rig();
        Assert.Equal("ody-chan:", rig.Provider.MatchPrefix("ody-chan: linux", out var channelsOnly));
        Assert.True(channelsOnly);
        Assert.Equal("ody-chan:", rig.Provider.MatchPrefix("  ODY-CHAN :linux", out channelsOnly));
        Assert.True(channelsOnly);
        Assert.Equal("ody:", rig.Provider.MatchPrefix("ody: linux", out channelsOnly));
        Assert.False(channelsOnly);
        Assert.Null(rig.Provider.MatchPrefix("linux", out channelsOnly));
        Assert.False(channelsOnly);

        Assert.True(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "ody-chan: linux", UserId = Alice }, _ => false, "ody-chan:"));
        Assert.False(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "ody-chan: linux", UserId = null }, _ => false, "ody-chan:"));
        Assert.False(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "ody-chan: linux", UserId = Alice, IncludeItemTypes = new[] { Jellyfin.Data.Enums.BaseItemKind.Audio } }, _ => false, "ody-chan:"));
        Assert.False(OdyseeSearchProvider.IsEligible(new SearchProviderQuery { SearchTerm = "ody-chan: li", UserId = Alice }, _ => false, "ody-chan:"));

        rig.Settings.OdyseeSearchEnabled = false;
        Assert.False(rig.Provider.CanSearch(new SearchProviderQuery { SearchTerm = "ody-chan: linux", UserId = Alice }));
        Assert.Equal(0, rig.Metrics.Snapshot().Counters[PluginCounter.SearchPrefixMiss]);

        rig.Settings.OdyseeSearchEnabled = true;
        rig.Settings.ChannelSearchPrefix = "c:";
        Assert.False(rig.Provider.CanSearch(new SearchProviderQuery { SearchTerm = "ody-chan: linux", UserId = Alice }));
        Assert.Equal(1, rig.Metrics.Snapshot().Counters[PluginCounter.SearchPrefixMiss]);
        Assert.Equal("c:", rig.Provider.MatchPrefix("C: linux", out channelsOnly));
        Assert.True(channelsOnly);
    }

    [Fact]
    public async Task ChannelPrefix_FollowsTheSameRules_IdentityQuotaIsolationAndNoTermInLogs()
    {
        var rig = new Rig();
        var channelId = Rig.Id('c');
        rig.ChannelSearch.Ids = new[] { channelId };
        rig.Catalog.Respond = q => q.ClaimIds.Select(i => Channel(i, "Linux")).ToList();

        // No session identity (API key or other user): no entry, no call.
        rig.Principal.User = null;
        Assert.Empty(await rig.SearchRaw(Alice, "ody-chan: " + Secret));
        rig.Principal.User = Bob;
        Assert.Empty(await rig.SearchRaw(Alice, "ody-chan: " + Secret));
        Assert.Equal(0, rig.ChannelSearch.Calls);
        Assert.Equal(0, rig.Store.Count);

        // Alice's channels never reach Bob's slot.
        rig.Principal.User = Alice;
        Assert.Empty(await rig.SearchRaw(Alice, "ody-chan: " + Secret));
        await WaitForCompletion(rig, 0);
        Assert.Single(rig.Store.ChannelsForSlot(0));
        Assert.Empty(rig.Store.ChannelsForSlot(1));
        Assert.Null(rig.Registries.For(1).Find(channelId));

        // Shared quota of new terms (6 per user per 10 min): 5 more general terms, then the channel term is refused.
        for (var i = 0; i < SearchFolderStore.NewTermsPerUser - 1; i++)
        {
            await rig.Search(Alice, "term" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        Assert.Empty(await rig.SearchRaw(Alice, "ody-chan: another"));
        Assert.Equal(1, rig.Metrics.Snapshot().Counters[PluginCounter.SearchQuotaRefused]);

        Assert.All(rig.ProviderLog.Lines.Concat(rig.MaterializerLog.Lines), l => Assert.DoesNotContain(Secret, l.Text, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ChannelPrefix_CancelledRequest_NeverThrows()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.ChannelSearch.Ids = new[] { Rig.Id('c') };
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        Assert.Empty(await rig.SearchRaw(Alice, "ody-chan: linux", cts.Token));
    }

    [Fact]
    public async Task PrefixedSearch_FingerprintsTheStrippedTerm()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Text.Ids = new[] { Rig.Id('a') };
        await rig.SearchRaw(Alice, "ody: Linux");
        await rig.SearchRaw(Alice, "ODY:linux"); // same term: same folder, no new call
        Assert.Equal(1, rig.Text.Calls);
        Assert.Equal(1, rig.Store.Count);
    }

    [Fact]
    public async Task PrefixedSearch_FindsChannels_RecordsThemInTheSlotRegistry_AndInTheFoundFolder()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Text.Ids = new[] { Rig.Id('a') };
        var channelId = new string('c', 40);
        rig.ChannelSearch.Ids = new[] { channelId };
        rig.Catalog.Respond = q => q.ClaimIds.Select(i => i == channelId
            ? new OdyseeClaim { ClaimId = i, Name = "@linux", ValueType = "channel", Value = new ClaimValue { Title = "Linux" } }
            : Claims.Free(i)).ToList();

        var results = await rig.Search(Alice, "linux");

        Assert.Single(results); // the provider only returns videos
        Assert.Equal(channelId, Assert.Single(rig.Store.ChannelsForSlot(0)).ClaimId);
        Assert.Empty(rig.Store.ChannelsForSlot(1));
        Assert.Equal("Linux", rig.Registries.For(0).Find(channelId)!.Title);
        Assert.Null(rig.Registries.For(1).Find(channelId));
        Assert.Equal(1, rig.Metrics.Snapshot().Counters[PluginCounter.SearchChannelsFound]);
    }

    [Fact]
    public async Task ChannelSearchFailure_NeverBreaksTheVideoResults_NorLogsTheTerm()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Text.Ids = new[] { Rig.Id('a') };
        rig.ChannelSearch.Ids = new[] { new string('c', 40) };
        rig.Catalog.Respond = q => q.ClaimIds.Any(i => i == new string('c', 40))
            ? throw new OdyseeApiException(OdyseeApiErrorKind.Http, "POST claim_search " + Secret)
            : q.ClaimIds.Select(i => Claims.Free(i)).ToList();

        Assert.Single(await rig.Search(Alice, Secret));
        Assert.Empty(rig.Store.ChannelsForSlot(0));
        Assert.All(rig.ProviderLog.Lines.Concat(rig.MaterializerLog.Lines), l => Assert.DoesNotContain(Secret, l.Text, StringComparison.OrdinalIgnoreCase));
    }
}
