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

/// <summary>Cycle de vie de la recherche (ADR-002 §7, §8) : quotas, identité, terme, annulation, purge.</summary>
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

        public System.Collections.Concurrent.ConcurrentQueue<Guid> Refreshed { get; } = new(); // appelé en parallèle (RefreshParallelism)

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

    private sealed class NoFavorites : IChannelFavoritesHost
    {
        public Guid? OwnerOf(int slot) => null;

        public bool? IsFavorite(int slot, Guid owner, string folderExternalId) => null;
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

        public Rig(TimeSpan? wait = null)
        {
            Cache = new BoundedMemoryCache(timeProvider: Time);
            Store = new SearchFolderStore(Keys, Time);
            Host = new FakeHost(Store);
            var thumbs = new ThumbnailUrlCache(Cache);
            var folder = new FolderCatalog(Catalog, Text, Cache, new FakeSettings(), thumbs, Time);
            var channels = new ChannelCatalog(Catalog, ChannelSearch, Cache, thumbs);
            var creators = new CreatorFolders(Registries, folder, channels, new FakeIdentity(), new NoFavorites(), Store, Time);
            var materializer = new SearchMaterializer(folder, Host, new FakeIdentity(), Metrics, MaterializerLog, channels, creators);
            Provider = new OdyseeSearchProvider(Store, materializer, Host, Principal, new FakeIdentity(), null!, Metrics, ProviderLog, Time, wait ?? TimeSpan.FromSeconds(5), Settings);
        }

        public static string Id(char c) => new(c, 40);

        /// <summary>Recherche AVEC le préfixe <c>ody: </c> (v0.2.0 étape B).</summary>
        public Task<IReadOnlyList<SearchResult>> Search(Guid user, string term, CancellationToken ct = default)
            => Provider.SearchAsync(new SearchProviderQuery { SearchTerm = "ody: " + term, UserId = user }, ct);

        /// <summary>Recherche telle que saisie, sans préfixe ajouté.</summary>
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
        rig.Host.Existing[existing] = Guid.NewGuid(); // déjà dans « Tendances » du canal d'Alice

        var results = await rig.Search(Alice, "linux");

        Assert.Equal(3, results.Count);
        Assert.Equal(existing, results[1].ItemId);
        Assert.Equal(2, rig.Host.Refreshed.Count);
        Assert.DoesNotContain(existing, rig.Host.Refreshed);
        Assert.True(results[0].Score > results[1].Score);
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
        Assert.All(rig.Host.Listed, e => Assert.Equal("0", e)); // dossier « Recherche » de l'emplacement d'Alice
        Assert.All(rig.ProviderLog.Lines.Concat(rig.MaterializerLog.Lines), l => Assert.DoesNotContain(Secret, l.Text, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(rig.MaterializerLog.Lines, l => l.Level == LogLevel.Warning);

        // Clé de cache : empreinte seule. Le terme en clair ne retrouve rien, l'empreinte oui.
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

        // L'entrée en vol n'a pas été retirée : un deuxième appel pendant la matérialisation ne la relance pas.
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

        rig.Principal.User = Alice; // administrateur Alice, userId=Bob
        Assert.Empty(await rig.Search(Bob, "linux"));
        rig.Principal.User = null; // clé API ou aucun contexte
        Assert.Empty(await rig.Search(Bob, "linux2"));
        Assert.Empty(rig.Host.Listed);
        Assert.Equal(0, rig.Text.Calls);

        rig.Principal.User = Bob;
        Assert.Single(await rig.Search(Bob, "linux3"));
        Assert.Equal(new[] { "1" }, rig.Host.Listed);
        Assert.Single(rig.Store.ClaimsForSlot(1));
        Assert.Empty(rig.Store.ClaimsForSlot(0)); // rien chez Alice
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

        // Principal visible mais utilisateur demandé masqué : refus aussi.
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
        Assert.True(store.Acquire(Bob, "another", "another").Created); // quota indépendant
        Assert.False(store.Acquire(Alice, "term0", "term0").Refused); // déjà en cache : ne compte pas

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

        Assert.Equal(1, await purge.PurgeOnceAsync(default)); // premier passage (après un redémarrage : purge de tout)
        Assert.Equal(0, await purge.PurgeOnceAsync(default)); // rien n'a changé

        time.Now = time.Now.AddMinutes(61); // recherche expirée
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
        rig.Host.Existing[first.ItemId] = rig.Host.GetSearchFolderId(0); // créé sous « Recherche »
        rig.Time.Now = rig.Time.Now.AddMinutes(6);

        var second = Assert.Single(await rig.Search(Alice, "linux"));

        Assert.Equal(first.ItemId, second.ItemId);
        Assert.Single(rig.Host.Listed); // déjà présent : aucun nouveau listage
        Assert.Single(rig.Store.ClaimsForSlot(0)); // gardé par la nouvelle entrée, sans doublon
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

    // ----- préfixe « ody: » (v0.2.0 étape B) -----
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
        Assert.Empty(await rig.Search(Alice, "linux")); // « ody: linux » ne commence pas par « o: »
        Assert.Equal(0, rig.Text.Calls);
        Assert.Single(await rig.SearchRaw(Alice, "O: linux"));
        Assert.Equal(1, rig.Text.Calls);
    }

    [Fact]
    public async Task PrefixedSearch_FingerprintsTheStrippedTerm()
    {
        var rig = new Rig();
        rig.Principal.User = Alice;
        rig.Text.Ids = new[] { Rig.Id('a') };
        await rig.SearchRaw(Alice, "ody: Linux");
        await rig.SearchRaw(Alice, "ODY:linux"); // même terme : même dossier, aucun nouvel appel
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

        Assert.Single(results); // le fournisseur ne rend que des vidéos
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
